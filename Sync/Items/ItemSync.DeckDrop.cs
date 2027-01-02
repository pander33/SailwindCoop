using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal readonly struct DeckDropScope
    {
        internal readonly ulong World;
        internal readonly uint Bubble, Epoch, Leader, Generation, Transfer;
        internal readonly int Item;
        internal readonly ushort Boat;
        internal readonly Guid Vessel;
        internal DeckDropScope(ulong world,uint bubble,uint epoch,uint leader,int item,ushort boat,Guid vessel,uint generation,uint transfer)
        { World=world; Bubble=bubble; Epoch=epoch; Leader=leader; Item=item; Boat=boat; Vessel=vessel; Generation=generation; Transfer=transfer; }
        // A missing projection (held, in a cart, attached, streamed out or not the simulator) has no deck.
        internal static bool CanWake(ushort accepted, ushort resolved, bool kinematic) =>
            !kinematic && accepted != 0 && accepted != BoatLocator.NoBoat && accepted == resolved;
        internal bool Same(DeckDropScope other) => Item>0 && World!=0 && Bubble!=0 && Epoch!=0 && Leader!=0 &&
            World==other.World && Bubble==other.Bubble && Epoch==other.Epoch && Leader==other.Leader && Item==other.Item &&
            Boat==other.Boat && Vessel==other.Vessel && Generation==other.Generation && Transfer==other.Transfer;
    }

    internal enum PendingDeckReleaseAction : byte { Wait, Cancel, ReleaseVelocity, ReleaseZero, Reconcile }
    internal enum PendingDeckLedgerDisposition : byte { Replay, CurrentOnly, Wait, Cancel }

    // One queued Drop's accepted placement witness; no persisted history or replay log.
    internal static class PendingDeckPlacementWitness
    {
        internal static bool NeedsDelayedRelease(bool surfaceOrContainer, bool looseBoatDrop, bool projectionReady) =>
            surfaceOrContainer || (looseBoatDrop && !projectionReady);

        // These effects change the item's content/presentation, not its holder,
        // support or parent. RodHook changes the rod, not the separate hook item.
        internal static bool PreservePendingRelease(ItemAction action, bool pending) =>
            pending && (action == ItemAction.State || action == ItemAction.Unseal || action == ItemAction.RodHook);

        // The semantic drop has already been accepted. The native body may still be
        // attached to the old support until its target walk copy materializes.
        internal static void WriteAcceptedPose(ItemStateMsg state, CoordFrame frame, ushort boat,
            Vector3 pos, Quaternion rot)
        {
            state.Frame=frame;
            state.BoatIndex=boat;
            state.Pos=pos;
            state.Rot=rot;
            state.Vel=default; // never extrapolate a throw that has not been projected
            state.PoseTick=long.MinValue;
        }

        internal static bool Supersedes(uint accepted,uint incoming,bool placementApplied,bool changed) =>
            placementApplied && incoming>=accepted && (incoming>accepted || changed);

        internal static bool MayReplay(uint accepted,uint observed,ushort expectedBoat,ushort observedBoat,
            uint observedParent,bool retired) =>
            !retired && observed<=accepted && (observed<accepted ||
                (observedBoat==expectedBoat && observedParent==0));

        internal static bool SamePlacementObservation(ulong before, ulong observed) => before!=0 && before==observed;

        internal static PendingDeckLedgerDisposition ClassifyLedger(uint accepted,uint observed,
            ushort expectedBoat,ushort observedBoat,uint observedParent,bool found,bool floor,bool tombstone,bool scalarOnly,
            bool preAcceptedHandRow)
        {
            if(tombstone) return PendingDeckLedgerDisposition.Cancel;
            if(floor) return PendingDeckLedgerDisposition.Wait;
            if(scalarOnly) return PendingDeckLedgerDisposition.CurrentOnly;
            // A locally accepted request may have no prior SpawnObject ledger row
            // (locally authored item). Replay is still gated by exact item/lease/route.
            if(!found) return PendingDeckLedgerDisposition.Replay;
            // Confirmed custody was released after this exact row was observed.
            // The same revision can still describe its old support until our ACK;
            // a new observation receives no exemption, even with identical bytes.
            if(preAcceptedHandRow && observed<=accepted) return PendingDeckLedgerDisposition.Replay;
            if(MayReplay(accepted,observed,expectedBoat,observedBoat,observedParent,false))
                return PendingDeckLedgerDisposition.Replay;
            if(observedBoat!=expectedBoat || observedParent!=0) return PendingDeckLedgerDisposition.Wait;
            return PendingDeckLedgerDisposition.CurrentOnly;
        }
    }

    // A semantic Drop survives transient projection loss, but its original throw cannot.
    // These are not persisted operations; the ordinary item/session cancellation paths
    // own the lifetime of the queued release.
    internal sealed class PendingDeckReleaseGate
    {
        private bool _velocity;
        private bool _completed;
        internal bool OriginalRouteLost { get; private set; }

        internal PendingDeckReleaseGate(bool witness) { _velocity = witness; }
        internal void RetireThrow() { _velocity = false; }
        internal void RetireRoute() { OriginalRouteLost = true; RetireThrow(); }

        internal PendingDeckReleaseAction Observe(bool identity, bool superseded,
            bool currentRoute, bool projection, bool due)
        {
            if (_completed || !identity || superseded)
            {
                _completed = true;
                return PendingDeckReleaseAction.Cancel;
            }
            if (!currentRoute) RetireRoute();
            if (!projection) _velocity = false;
            if (!projection || !due) return PendingDeckReleaseAction.Wait;
            _completed = true;
            return _velocity ? PendingDeckReleaseAction.ReleaseVelocity :
                OriginalRouteLost ? PendingDeckReleaseAction.Reconcile : PendingDeckReleaseAction.ReleaseZero;
        }
    }

    public sealed partial class ItemSync
    {
        internal static bool LooseSimulatedDeck(ShipItem item, ItemRigidbody proxy, out ushort boat)
        {
            boat = BoatLocator.NoBoat;
            var sync = Instance;
            if (sync == null || item == null || proxy == null || item.itemRigidbodyC != proxy || !proxy.enabled ||
                !item.sold || item.nailed || item.held != null || LocalHand(item) || !sync._byItem.TryGetValue(item, out var e) ||
                e.NativeContainerReplica || sync._localHeld.ContainsKey(item) || _hiddenVisuals.ContainsKey(item) ||
                sync._pendingCargoRequests.ContainsKey(e.InstanceId) || sync._pendingCrateRequests.ContainsKey(e.InstanceId) ||
                sync.IsOperationCreated(item) || !sync.CanEnterPendingDynamic(item) || HooksHangMoreCompat.IsAttached(item) ||
                !TryGetSimulatedDeck(item,out ushort id)) return false;
            var walk = item.currentWalkCol;
            if (walk == null || !proxy.transform.IsChildOf(walk)) return false;
            boat=id;
            return true;
        }

        // The native distance timer deliberately runs every 5-8 s. An accepted transition
        // must not lose velocity merely because its previous projection still has the far bit.
        private static bool EffectiveOutOfRange(ShipItem item, ItemRigidbody proxy, bool native)
        {
            if (!native || !ItemPatches.NativeDeckRangeBound) return native;
            try
            {
                if (!LooseSimulatedDeck(item,proxy,out _)) return true;
                if (_refOutOfRange != null) _refOutOfRange(proxy) = false;
                else if (_fOutOfRange != null) _fOutOfRange.SetValue(proxy,false);
                else return true;
                return false;
            }
            catch { return true; }
        }

        private static void RefreshNativeDeckRange(ShipItem item, ItemRigidbody proxy)
        {
            if (proxy == null || !ItemPatches.NativeDeckRangeBound) return;
            ReadItemRigidbodyKinematicGuards(proxy, out bool native, out _);
            EffectiveOutOfRange(item, proxy, native); // clearing a bit never wakes a settled body
        }

        private bool TryCaptureDropRoute(ShipItem item, CoordFrame frame, ushort expectedBoat, out ItemEntry entry, out DeckDropScope scope)
        {
            scope = default;
            entry = null;
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var auth = coop?.Authority;
            if (!SessionGateway.IsBubbleLeader() || session == null || auth == null || session.WorldEpoch == 0 ||
                auth.ActiveBubbleId == 0 || auth.ActiveBubbleEpoch == 0 || item == null ||
                !_byItem.TryGetValue(item,out entry) || !IsCurrentItemEntry(entry) ||
                !_byInstanceId.TryGetValue(entry.InstanceId,out var current) || !ReferenceEquals(current,entry)) return false;
            uint transfer = 0, generation = 0;
            Guid vessel = Guid.Empty;
            ushort boat = BoatLocator.NoBoat;
            if (frame == CoordFrame.Boat)
            {
                boat = expectedBoat;
                if (boat == 0 || boat == BoatLocator.NoBoat || !SessionGateway.SimulatesBoat(boat) || DeckAuthorityHeld(boat) ||
                    session.Bubbles == null) return false;
                bool known = session.Bubbles.TryGetKnownVesselState(boat,out var currentHull) &&
                    currentHull != null && currentHull.VesselId != Guid.Empty && currentHull.Generation != 0;
                if (auth.TryGetActiveScopedLease(boat,out var lease))
                {
                    // A current, exact scoped lease witnesses the accepted transition
                    // even if the native geometry/manifest has not materialized yet.
                    if (lease.Vessel == Guid.Empty || lease.Generation == 0 || lease.Transfer == 0 ||
                        (known && (lease.Vessel != currentHull.VesselId || lease.Generation != currentHull.Generation)))
                        return false;
                    vessel = lease.Vessel; generation = lease.Generation; transfer = lease.Transfer;
                }
                else
                {
                    if (session.SupportsScopedAuthorityV1 || !known) return false;
                    vessel = currentHull.VesselId; generation = currentHull.Generation;
                }
            }
            else if (frame != CoordFrame.World) return false;
            scope = new DeckDropScope(session.WorldEpoch,auth.ActiveBubbleId,auth.ActiveBubbleEpoch,
                auth.LeaderNetId,entry.InstanceId,boat,vessel,generation,transfer);
            return true;
        }

        private bool SamePendingReleaseItem(PendingDynamicRelease p)
        {
            return p.Item != null && p.World != 0 && CoopBehaviour.Instance?.Dedicated?.WorldEpoch == p.World &&
                _byItem.TryGetValue(p.Item,out var entry) && ReferenceEquals(entry,p.Entry) && IsCurrentItemEntry(entry) &&
                _byInstanceId.TryGetValue(entry.InstanceId,out var current) && ReferenceEquals(entry,current) &&
                !_tombstones.Contains(entry.InstanceId);
        }

        private bool PendingReleaseSuperseded(PendingDynamicRelease p)
        {
            var item=p.Item;
            return item.held!=null || LocalHand(item) || p.Entry.HolderNetId!=0 || p.Entry.InventorySlot>=0 ||
                _localHeld.ContainsKey(item) || InPersonalInventory(item) || CrateIdOf(p.Entry)!=0 || CargoPortOf(item)>=0 ||
                p.Entry.NativeContainerReplica || item.nailed || ItemComponents.InStove(item) ||
                IsHanging(item) || HooksHangMoreCompat.IsAttached(item) || HangingHammocksCompat.IsHung(item);
        }

        // Separate logical route from current physical support. Missing geometry is
        // not shore and does not permit a second simulator, even for an accepted Drop.
        private bool DropProjectionReady(ShipItem item, CoordFrame frame, ushort expectedBoat)
        {
            var proxy=item.itemRigidbodyC;
            if (!SessionGateway.IsBubbleLeader() || !GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                proxy==null || proxy.GetBody()==null || !item.gameObject.activeInHierarchy ||
                !proxy.gameObject.activeInHierarchy || !CanEnterPendingDynamic(item) || DeckAuthorityHeld(item))
                return false;
            if (frame==CoordFrame.World) return ItemSupportBoat(item)==null;
            return frame==CoordFrame.Boat && TryGetSimulatedDeck(item,out var boat) && boat==expectedBoat &&
                proxy.transform.IsChildOf(item.currentWalkCol);
        }

        private PendingDynamicRelease FindPendingDynamic(ItemEntry entry)
        {
            foreach(var pending in _pendingDynamic)
                if(ReferenceEquals(pending.Entry,entry)) return pending;
            return null;
        }

        private bool CanPublishPendingDropPose(PendingDynamicRelease p)
        {
            return p!=null && !p.Gate.OriginalRouteLost && !p.BlockPlacementReplay &&
                SamePendingReleaseItem(p) && !PendingReleaseSuperseded(p) &&
                !AwaitingAuthoritativeDropPlacement(p) &&
                ReadPendingDropLedger(p)==PendingDeckLedgerDisposition.Replay &&
                TryCaptureDropRoute(p.Item,p.Frame,p.Boat,out _,out var route) && p.Scope.Same(route);
        }

        private bool TryWritePendingDropPose(ItemEntry entry, ItemStateMsg state)
        {
            var p=FindPendingDynamic(entry);
            if(p?.Frame!=CoordFrame.Boat || !CanPublishPendingDropPose(p)) return false;
            PendingDeckPlacementWitness.WriteAcceptedPose(state,p.Frame,p.Boat,p.Pos,p.Rot);
            entry.HaveLast=false;
            return true;
        }

        private bool PendingBoatDrop(ItemEntry entry) => FindPendingDynamic(entry)?.Frame==CoordFrame.Boat;

        private bool BlocksPendingBoatDropPublication(ItemEntry entry)
        {
            var p=FindPendingDynamic(entry);
            return p?.Frame==CoordFrame.Boat && !CanPublishPendingDropPose(p);
        }

        // The normal Drop and later semantic replies use the same publication
        // guard. A newer semantic revision is not a newer physical placement.
        private bool TryBuildAcceptedItemState(ItemEntry entry, out ItemStateMsg state, out bool pendingRelease)
        {
            var pending=FindPendingDynamic(entry);
            if(pending!=null && PendingReleaseSuperseded(pending))
            {
                CancelPendingDynamic(entry.Item); // actual membership/attachment changed
                pending=null;
            }
            pendingRelease=pending!=null;
            // The new authoritative baseline owns a retired placement witness.
            if(BlocksPendingBoatDropPublication(entry))
            {
                state=null;
                return false;
            }
            state=BuildState(entry,_clock.ServerTick);
            if(pendingRelease) RecordPublishedDrop(entry,state.Revision);
            return true;
        }

        private void RecordPublishedDrop(ItemEntry entry,uint revision)
        {
            foreach(var p in _pendingDynamic)
                if(ReferenceEquals(p.Entry,entry))
                    p.AcceptedRevision=Math.Max(p.AcceptedRevision,revision);
        }

        private bool AwaitingAuthoritativeDropPlacement(PendingDynamicRelease p)
        {
            int id=p.Entry.InstanceId;
            return (_restoringItems.TryGetValue(id,out var restore) && restore.Revision>=p.AcceptedRevision) ||
                (_pendingDedicatedBootstrapSpawns.TryGet(id,out var deferred) &&
                    deferred?.Record!=null && deferred.Record.ItemRevision>=p.AcceptedRevision);
        }

        private static ulong CapturePreDropPlacementObservation(int id)
        {
            var ledger=CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            return ledger!=null && ledger.TryGet((uint)id,out var row) && !row.IsTombstone ? row.PlacementObservation : 0;
        }

        private static PendingDeckLedgerDisposition ReadPendingDropLedger(PendingDynamicRelease p)
        {
            uint id=(uint)p.Entry.InstanceId;
            var ledger=CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            ushort deck=p.Frame==CoordFrame.Boat ? p.Boat : (ushort)0;
            ClientItemLedgerEntry row=default;
            bool found=ledger!=null && ledger.TryGet(id,out row);
            bool scalar=found && p.HasScalarReceipt && p.ScalarReceipt.Revision==row.Revision &&
                p.ScalarReceipt.BoatIndex==row.BoatIndex && p.ScalarReceipt.ParentItemId==row.ParentItemId &&
                PendingDeckPlacementWitness.SamePlacementObservation(p.ScalarReceipt.PlacementObservation,row.PlacementObservation);
            bool priorHand=found && PendingDeckPlacementWitness.SamePlacementObservation(p.PreDropPlacementObservation,row.PlacementObservation);
            return PendingDeckPlacementWitness.ClassifyLedger(p.AcceptedRevision,row.Revision,deck,row.BoatIndex,
                row.ParentItemId,found,ledger?.BlocksAdminProjection(id,p.AcceptedRevision)==true,
                ledger?.IsTombstoned(id)==true,scalar,priorHand);
        }

        // The direct consumable receipt did not apply placement, even if its common
        // snapshot wrapper described a nominal shore/box row. It cannot authorize
        // a throw or old positional repair; only this exact scalar receipt is exempt
        // from the conflicting-placement wait.
        private void ObservePendingDropScalarOnly(ItemEntry entry,uint revision)
        {
            var ledger=CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if(ledger==null || !ledger.TryGet((uint)entry.InstanceId,out var row) ||
                row.IsTombstone || row.Revision!=revision) return;
            foreach(var p in _pendingDynamic)
            {
                if(!ReferenceEquals(p.Entry,entry) || revision<p.AcceptedRevision) continue;
                p.HasScalarReceipt=true;
                p.ScalarReceipt=row;
                p.Gate.RetireThrow();
                p.BlockPlacementReplay=true;
            }
        }

        // Called only at the actual authoritative placement application, after revision,
        // native custody, spatial and attachment guards all passed.
        private PendingDynamicRelease SupersedePendingDropPlacement(ItemEntry entry,uint revision,
            CoordFrame frame,ushort boat,Vector3 pos,Quaternion rot)
        {
            foreach(var p in _pendingDynamic)
            {
                if(!ReferenceEquals(p.Entry,entry) || revision<p.AcceptedRevision) continue;
                bool changed=p.Frame!=frame || (frame==CoordFrame.Boat && p.Boat!=boat) ||
                    (p.Pos-pos).sqrMagnitude>1e-8f || Quaternion.Angle(p.Rot,rot)>0.01f;
                p.Gate.RetireThrow(); // even a matching current snapshot does not replay a throw
                if(!PendingDeckPlacementWitness.Supersedes(p.AcceptedRevision,revision,true,changed)) return null;
                p.Gate.RetireRoute();
                p.HasScalarReceipt=false;
                p.Frame=frame;
                p.Boat=boat;
                p.AcceptedRevision=revision;
                // Do not write the retired pose; the authoritative projection below does that.
                return p;
            }
            return null;
        }

        private void CompleteSupersedingDropPlacement(PendingDynamicRelease p,bool loose)
        {
            if(p==null) return;
            if(!loose || PendingReleaseSuperseded(p))
            {
                CancelPendingDynamic(p.Item);
                return;
            }
            // If geometry is temporarily unavailable the retained marker only reconciles
            // this new placement, never retries the old accepted Drop.
            if(!DropProjectionReady(p.Item,p.Frame,p.Boat)) return;
            RestoreAcceptedFreeProjection(p.Item);
            CancelPendingDynamic(p.Item);
        }

        private void RestoreAcceptedFreeProjection(ShipItem item)
        {
            // Current item pose may come from a newer authoritative snapshot. Restore
            // interaction and native physics only; never overwrite it with an old throw.
            SetRemoteInventoryVisual(item,hidden:false);
            RestoreInteractableLayer(item);
            SetRootCollider(item,true);
            SetPuppet(item,false,releaseToVanilla:true);
            RefreshNativeDeckRange(item,item.itemRigidbodyC);
        }

        private void CancelDeferredDeckVelocity(ushort boat)
        {
            for(int i=_pendingDynamic.Count-1;i>=0;i--)
                if(_pendingDynamic[i].Frame==CoordFrame.Boat && _pendingDynamic[i].Boat==boat)
                    _pendingDynamic[i].Gate.RetireRoute();
        }

        private void RetryAcceptedDropProjection(PendingDynamicRelease p)
        {
            if (p.Frame!=CoordFrame.Boat || !CanEnterPendingDynamic(p.Item) || p.Gate.OriginalRouteLost ||
                DeckAuthorityHeld(p.Item) || !GameState.playing || GameState.currentlyLoading || GameState.recovering) return;
            var bubbles=CoopBehaviour.Instance?.Dedicated?.Bubbles;
            if (bubbles==null || !bubbles.TryGetKnownVesselState(p.Boat,out var known) || known==null ||
                known.VesselId!=p.Scope.Vessel || known.Generation!=p.Scope.Generation) return;
            var hull=BoatLocator.FindByIndex(p.Boat);
            if (hull==null || !hull.gameObject.activeInHierarchy) return;
            var item=p.Item;
            // Same accepted transition, same lease and hull, hasn't been superseded.
            // Reconstruct from the boat-local wire pose (not a stale world-space position).
            item.transform.SetPositionAndRotation(hull.TransformPoint(p.Pos),hull.rotation*p.Rot);
            EnsureBoatParentState(item,p.Boat);
            MoveProxyToItem(item,kinematic:true,Vector3.zero);
        }
    }
}

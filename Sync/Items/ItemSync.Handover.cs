using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private bool IsLooseHandoverItem(ItemEntry entry, Transform boat)
        {
            if (entry == null || entry.InstanceId <= 0 || BlocksNativeLampLegacyItem(entry.InstanceId) || entry.PendingDrop || entry.PendingDropHandover)
                return false;
            ShipItem item = entry.Item;
            return item != null && item.currentActualBoat == boat && item.gameObject.activeInHierarchy &&
                   !item.nailed && !LocalHand(item) && !_localHeld.ContainsKey(item) &&
                   !_hiddenVisuals.ContainsKey(item) && !IsOperationCreated(item) && CanEnterPendingDynamic(item);
        }

        // Match checkpoint/manifest coordinates: item pose in saveable body space, not hull
        // space. Proxy velocities are kept in walk-collider space, local to the same deck.
        internal DeckItemPoseDto[] CaptureHandoverDeckItems(Transform boat)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return Array.Empty<DeckItemPoseDto>();
            var poses = new List<DeckItemPoseDto>();
            Quaternion inverse = Quaternion.Inverse(body.rotation);
            for (int i = 0; i < _items.Count && poses.Count < VesselHandoverSnapshotMsg.MaxLiveItems; i++)
            {
                ItemEntry entry = _items[i];
                if (!IsLooseHandoverItem(entry, boat) ||
                    !_byInstanceId.TryGetValue(entry.InstanceId, out ItemEntry current) || current != entry) continue;
                ShipItem item = entry.Item;
                var proxy = item.itemRigidbodyC;
                var rb = proxy != null ? proxy.GetBody() : null;
                Transform frame = item.currentWalkCol != null ? item.currentWalkCol : body;
                bool moving = rb != null && !rb.isKinematic && !rb.IsSleeping();
                poses.Add(new DeckItemPoseDto
                {
                    ItemId = (uint)entry.InstanceId,
                    PrefabIndex = entry.PrefabIndex,
                    ItemRevision = GetTrackedRevision(entry.InstanceId),
                    LocalPos = body.InverseTransformPoint(item.transform.position),
                    LocalRot = WorldPortCatalog.NormalizeOrIdentity(inverse * item.transform.rotation),
                    LinearVel = moving ? frame.InverseTransformDirection(rb.velocity) : Vector3.zero,
                    AngularVel = moving ? frame.InverseTransformDirection(rb.angularVelocity) : Vector3.zero,
                });
            }
            return poses.ToArray();
        }

        // Combined admin relocation requires complete canonical coverage,
        // unlike sparse ordinary handover. A restored native chart may be
        // attached/kinematic and intentionally excluded from loose physics.
        // Observe its exact existing attachment; never puppet or re-author it.
        private bool TryObserveAdminBoundChart(ItemEntry entry, Transform boat, Transform walk, Transform body,
            out AdminPlayerMoveControl.BoundChart witness)
        {
            witness=null;
            if(entry==null||entry.InstanceId<=0||!DeckChartWire.Native(entry.PrefabIndex)||
                !(entry.Item is ShipItemFoldable item)||item==null||item.mapChart==null||!item.sold||
                item.currentActualBoat!=boat||item.currentWalkCol!=walk||
                item.transform.parent!=boat||!item.gameObject.activeInHierarchy||!item.wallAttachment||item.nailed||
                item.held!=null||LocalHand(item)||(MapTableCamera.instance!=null&&MapTableCamera.instance.currentMap==item)||
                !IsCurrentItemEntry(entry))return false;
            var saveable=item.GetComponent<SaveablePrefab>();
            var session=NativeLampSession;
            if(!HasStableIdentity(item,saveable)||saveable.instanceId!=entry.InstanceId||
                session==null||session.GuardsNativeLampPlacement((uint)entry.InstanceId)||
                !HasResolvedSharedDeckPlacement(item,entry.InstanceId)||
                _tombstones.Contains(entry.InstanceId)||_destroyingItems.Contains(item)||
                !_seededServerRevisions.TryGetValue(entry.InstanceId,out uint revision)||revision==0||
                revision!=GetTrackedRevision(entry.InstanceId)||
                !session.ItemLedger.TryGet((uint)entry.InstanceId,out var row)||row.IsTombstone||row.Revision!=revision||
                row.BoatIndex!=BoatLocator.IndexOf(boat)||row.ParentItemId!=0||
                entry.HolderNetId!=0||entry.InventorySlot>=0||entry.NativeContainerReplica||
                entry.PendingDrop||entry.PendingDropHandover||entry.Gate.CaptureSnapshot().Pending!=0||
                entry.LastLocalRequest!=entry.AppliedLocalRequest||_localHeld.ContainsKey(item)||
                _hiddenVisuals.ContainsKey(item)||IsOperationCreated(item)||InPersonalInventory(item)||
                CrateIdOf(entry)!=0||CargoPortOf(item)>=0||ItemComponents.HasPendingBinding(item))return false;
            var proxy=item.itemRigidbodyC;var rb=proxy!=null?proxy.GetBody():null;
            if(proxy==null||rb==null||!rb.isKinematic||!proxy.attached||proxy.inStove||
                !proxy.transform.IsChildOf(walk)||proxy.GetCurrentInventorySlot()!=null||proxy.GetCurrentBox()!=null||
                ItemComponents.InStove(item)||IsHanging(item)||HooksHangMoreCompat.IsAttached(item))return false;
            // Accept verified native wall contact OR the existing retained
            // canonical restored-wall observation, never mere attached=true.
            if(!CanPublishRestoredWallPose(item,entry.InstanceId,boat)&&
                (!TryObserveRetainedEmbeddedWall(item,saveable,boat,out var retained)||retained!=revision))return false;
            // Retained native map roots can fail a passive wall ray/alignment
            // even while the visual exactly matches its saved canonical row.
            // Use the same native save witness as the final Embedded cut;
            // it is an observation, never permission to author a replacement.
            var data=saveable.PrepareSaveData();
            if(data==null||data.instanceId!=entry.InstanceId||data.prefabIndex!=entry.PrefabIndex||
                data.itemParentObject<=0||data.itemParentObject!=BoatLocator.SceneIndexOf(BoatLocator.IndexOf(boat))||
                data.inventorySlot>=0||data.crateId!=0||data.isNailed||
                float.IsNaN(data.itemHealth)||float.IsInfinity(data.itemHealth)||
                float.IsNaN(data.itemAmount)||float.IsInfinity(data.itemAmount))return false;
            witness=new AdminPlayerMoveControl.BoundChart{ItemId=(uint)entry.InstanceId,PrefabIndex=entry.PrefabIndex,
                Revision=revision,LocalPos=body.InverseTransformPoint(item.transform.position),
                LocalRot=WorldPortCatalog.NormalizeOrIdentity(Quaternion.Inverse(body.rotation)*item.transform.rotation),
                Health=data.itemHealth,Amount=data.itemAmount};
            return AdminPlayerTeleportWire.Finite(witness.LocalPos)&&AdminDeckTeleportWire.Rotation(witness.LocalRot);
        }

        internal AdminPlayerMoveControl.BoundChart[] CaptureAdminMoveBoundCharts(Transform boat,Transform walk)
        {
            var body=BoatSync.ResolveSaveableBody(boat);
            if(body==null||walk==null)return Array.Empty<AdminPlayerMoveControl.BoundChart>();
            var result=new List<AdminPlayerMoveControl.BoundChart>();
            foreach(var entry in _items)
            {
                if(entry?.Item==null||entry.Item.currentActualBoat!=boat||!DeckChartWire.Native(entry.PrefabIndex)||
                    IsLooseHandoverItem(entry,boat))continue;
                if(TryObserveAdminBoundChart(entry,boat,walk,body,out var witness))
                {
                    if(result.Count>=VesselHandoverSnapshotMsg.MaxLiveItems)break;
                    result.Add(witness);
                }
                else
                {
                    var item=entry.Item;var proxy=item.itemRigidbodyC;
                    Plugin.Logger?.LogInfo("[Admin move] native chart not qualified: #"+entry.InstanceId+
                        " attached="+(proxy!=null&&proxy.attached)+" exactHull="+(item.transform.parent==boat)+
                        " exactWalk="+(item.currentWalkCol==walk)+" proxyBody="+(proxy!=null&&proxy.GetBody()!=null)+
                        " kinematic="+(proxy!=null&&proxy.GetBody()!=null&&proxy.GetBody().isKinematic)+
                        " wall="+item.wallAttachment);
                }
            }
            return result.ToArray();
        }

        internal bool AdminMoveBoundChartsStillCurrent(Transform boat,Transform walk,AdminPlayerMoveControl.BoundChart[] captured)
        {
            if(captured==null||captured.Length==0)return true;
            var body=BoatSync.ResolveSaveableBody(boat);
            if(body==null||walk==null)return false;
            foreach(var old in captured)
                if(old==null||!_byInstanceId.TryGetValue((int)old.ItemId,out var entry)||
                    !TryObserveAdminBoundChart(entry,boat,walk,body,out var current)||
                    current.ItemId!=old.ItemId||current.PrefabIndex!=old.PrefabIndex||current.Revision!=old.Revision||
                    !current.Health.Equals(old.Health)||!current.Amount.Equals(old.Amount)||
                    (current.LocalPos-old.LocalPos).sqrMagnitude>.001f*.001f||
                    Math.Abs(Quaternion.Dot(current.LocalRot,old.LocalRot))<.999999f)return false;
            return true;
        }

        // Unlike a normal leader takeover, this operation only puppeted its
        // explicitly captured loose rows. Do not thaw unrelated static
        // attachments (especially the separate bound-chart witnesses).
        internal bool ReleaseAdminMoveDeckItems(Transform boat,DeckItemPoseDto[] poses,out string reason)
        {
            reason=null;
            if(boat==null||poses==null)return DeckBlocked(out reason,"admin move missing held deck");
            foreach(var pose in poses)
            {
                if(pose==null||pose.ItemId==0||pose.ItemId>int.MaxValue||
                    !_byInstanceId.TryGetValue((int)pose.ItemId,out var entry))continue;
                var item=entry.Item;
                if(item==null||entry.PrefabIndex!=pose.PrefabIndex||item.currentActualBoat!=boat||
                    LocalHand(item)||entry.HolderNetId!=0||PreserveStoredItemOnPromotion(entry))continue;
                ReleaseNativeContainerReplica(entry);
                entry.HasHostSentPose=false;
                var proxy=SafeItemRigidbody(item);
                if(ShouldSkipPromotionPhysics(item,proxy))continue;
                SetPuppet(item,false,releaseToVanilla:true);
            }
            bool applied=ApplyHandoverDeckItems(boat,poses,out reason,restoreVelocity:true);
            QueueDeferredManifest();
            InvalidateLooseCache();
            return applied;
        }

        private uint ConfirmedHandoverRevision(int id)
        {
            // Previous local authoring and peer manifests can advance the visual
            // revision without advancing the server ledger. A negotiated
            // canonical handover must not skip the right pose for such an ID.
            if (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsDeckHandoverFence != true)
                return GetTrackedRevision(id);
            // ClientItemLedger also records peer snapshots for pruning; it is not
            // a trusted revision source here. This map is fed by server restores,
            // bootstrap and the server vessel manifest only.
            _seededServerRevisions.TryGetValue(id, out uint confirmed);
            return Math.Max(1u, confirmed);
        }

        internal readonly struct DeckFuelProof
        {
            internal readonly ShipItem Fuel;
            internal readonly ShipItemStove Stove;
            internal readonly ItemManifestDto FuelRow, StoveRow;
            internal readonly uint FuelId, StoveId, FuelRevision, StoveRevision;

            internal DeckFuelProof(ShipItem fuel, ShipItemStove stove, ItemManifestDto fuelRow, ItemManifestDto stoveRow)
            {
                Fuel = fuel;
                Stove = stove;
                FuelRow = fuelRow;
                StoveRow = stoveRow;
                FuelId = fuelRow.ItemId;
                StoveId = stoveRow.ItemId;
                FuelRevision = fuelRow.ItemRevision;
                StoveRevision = stoveRow.ItemRevision;
            }
        }

        internal sealed class HandoverDeckEvidence
        {
            internal readonly ushort BoatIndex;
            internal readonly Dictionary<uint, ItemManifestDto> Rows;
            internal readonly Dictionary<uint, DeckFuelProof> Fuel;

            internal HandoverDeckEvidence(ushort boatIndex, Dictionary<uint, ItemManifestDto> rows,
                Dictionary<uint, DeckFuelProof> fuelProofs)
            {
                BoatIndex = boatIndex;
                Rows = rows;
                Fuel = fuelProofs;
            }
        }

        private static bool DeckBlocked(out string reason, string detail, uint item = 0)
        {
            reason = item == 0 ? detail : "item #" + item + " " + detail;
            return false;
        }

        internal bool ReconcileHandoverDeck(ushort index, Transform boat, ItemManifestDto[] deck, DeckItemPoseDto[] poses,
            out HandoverDeckEvidence reconciled, out string reason)
        {
            reconciled = null;
            reason = null;
            if (deck == null) return DeckBlocked(out reason, "no deck manifest");
            if (!_baselineReady) return DeckBlocked(out reason, "item baseline");
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return DeckBlocked(out reason, "saveable body");
            if (NativeLampSession?.CanReconcileNativeFixtureDeck == false)
                return DeckBlocked(out reason, "fixture baseline");
            var rows = new Dictionary<uint, ItemManifestDto>(deck.Length);
            foreach (var row in deck)
            {
                if (row == null || row.ItemId == 0 || row.ItemId > int.MaxValue || rows.ContainsKey(row.ItemId))
                    return DeckBlocked(out reason, "invalid or duplicate row", row?.ItemId ?? 0);
                rows.Add(row.ItemId, row);
            }
            RefreshItems(force: true);
            HooksHangMoreCompat.PurgeStaleHolders();
            var fuelProofs = new Dictionary<uint, DeckFuelProof>();
            foreach (var row in deck)
            {
                int id = (int)row.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > row.ItemRevision ||
                    !_byInstanceId.TryGetValue(id, out var entry) || !(entry.Item is ShipItemStoveFuel item) ||
                    item == null || (!ItemComponents.InStove(item) && !SaysFuelInserted(entry.AppliedRemoteState, row)))
                    continue;

                // Capture before the reconciler can overwrite either endpoint's revision.
                if (TryMatchDeckFuel(entry, index, boat, row, rows, out var proof, requireRevision: false))
                    fuelProofs.Add(row.ItemId, proof);
                else if (!EjectMisplacedFuel(entry, index, boat, body, row, rows, FindFuelPose(poses, row.ItemId)))
                    return DeckBlocked(out reason, "unverified fuel/stove binding", row.ItemId);
            }
            foreach (var row in deck)
                if (!BlocksNativeLampLegacyItem((int)row.ItemId) && _byInstanceId.TryGetValue((int)row.ItemId, out var lamp) &&
                    lamp?.Item != null && lamp.Item.held == null &&
                    (ClearUnbackedNativeLampClaim(lamp.Item) || HasStaleLampHangFlags(lamp.Item)))
                    ClearStaleHangFlags(lamp.Item);
            ReconcileColdWakeupDeckItems(index, boat, deck, handoverRestore: true);
            // Hooks and stoves stand at their saved places now, so their positions can be compared.
            if (poses != null)
                foreach (var pose in poses)
                    if (pose != null && rows.TryGetValue(pose.ItemId, out var row) && !_tombstones.Contains((int)pose.ItemId) &&
                        ConfirmedHandoverRevision((int)pose.ItemId) <= pose.ItemRevision &&
                        _byInstanceId.TryGetValue((int)pose.ItemId, out var seated))
                        ReleaseMisplacedAttachment(seated, body, row, pose);
            RehangDeckLamps(boat, body, rows, poses);
            foreach (var row in deck)
            {
                int id = (int)row.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > row.ItemRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var item) || item?.Item == null)
                    return DeckBlocked(out reason, "missing replica", row.ItemId);
                if (item.PrefabIndex != row.PrefabIndex) return DeckBlocked(out reason, "wrong prefab", row.ItemId);
                if (fuelProofs.TryGetValue(row.ItemId, out var proof))
                {
                    if (!MatchesCapturedFuel(item, index, boat, rows, proof))
                        return DeckBlocked(out reason, "fuel binding changed", row.ItemId);
                    continue;
                }
                if (item.Item.currentActualBoat != boat) return DeckBlocked(out reason, "wrong boat", row.ItemId);
                if (item.Item.transform.parent != boat) return DeckBlocked(out reason, "wrong parent", row.ItemId);
                if (item.Item.itemRigidbodyC == null || item.Item.itemRigidbodyC.GetBody() == null)
                    return DeckBlocked(out reason, "missing proxy body", row.ItemId);
            }
            reconciled = new HandoverDeckEvidence(index, rows, fuelProofs);
            return true;
        }

        internal bool HandoverDeckReady(Transform boat, DeckItemPoseDto[] poses, HandoverDeckEvidence reconciled,
            out string reason)
        {
            reason = null;
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null || reconciled == null) return DeckBlocked(out reason, "missing body or reconciliation");
            if ((poses == null || poses.Length == 0) && reconciled.Fuel.Count == 0) return true;
            HooksHangMoreCompat.PurgeStaleHolders();
            RefreshItems(force: true);

            // A real Final may omit all bound fuel from LiveItems. The captured proof still
            // has to be valid at takeover, not just at manifest reconcile.
            foreach (var pair in reconciled.Fuel)
            {
                int id = (int)pair.Key;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > pair.Value.FuelRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var entry) ||
                    !MatchesCapturedFuel(entry, reconciled.BoatIndex, boat, reconciled.Rows, pair.Value))
                    return DeckBlocked(out reason, "fuel binding changed", pair.Key);
            }
            if (poses == null) return true;
            foreach (var pose in poses)
            {
                if (pose == null || pose.ItemId == 0 || pose.ItemId > int.MaxValue) continue;
                int id = (int)pose.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > pose.ItemRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var entry) || entry?.Item == null)
                    return DeckBlocked(out reason, "missing replica", pose.ItemId);
                bool seated = reconciled.Fuel.TryGetValue(pose.ItemId, out var proof);
                if (seated && pose.RepeatsStationaryDeckRow(proof.FuelRow)) continue;
                if (!seated && CanApplyDeckPose(entry, pose)) continue;
                if (!reconciled.Rows.TryGetValue(pose.ItemId, out var row))
                    return DeckBlocked(out reason, "non-loose item conflicts with overlay", pose.ItemId);
                bool stationary = pose.RepeatsStationaryDeckRow(row);
                // StoveFuel.Update can insert a log during a retry for an unrelated item. The previous
                // simulator may have reported that log moving, so its pose need not repeat the row.
                if (entry.Item is ShipItemStoveFuel && ItemComponents.InStove(entry.Item))
                {
                    if (stationary && TryMatchDeckFuel(entry, reconciled.BoatIndex, boat, row, reconciled.Rows, out proof))
                        reconciled.Fuel.Add(row.ItemId, proof);
                    else
                    {
                        if (!EjectMisplacedFuel(entry, reconciled.BoatIndex, boat, body, row, reconciled.Rows, pose))
                            return DeckBlocked(out reason, seated ? "conflicting fuel pose" : "late fuel binding unverified", pose.ItemId);
                        reconciled.Fuel.Remove(row.ItemId); // A not-yet-started proxy can still require another retry.
                        if (!CanApplyDeckPose(entry, pose)) return DeckBlocked(out reason, "loose fuel proxy not ready", pose.ItemId);
                    }
                    continue;
                }
                if (seated) return DeckBlocked(out reason, "conflicting fuel pose", pose.ItemId);
                // A cook slot takes a pot that touches it in the same way.
                if (ReleaseMisplacedAttachment(entry, body, row, pose) && CanApplyDeckPose(entry, pose)) continue;
                if (!stationary) return DeckBlocked(out reason, "non-loose item conflicts with overlay", pose.ItemId);
                if (!MatchesBoundDeckAttachment(entry, boat, body, row, reconciled.Rows, out reason)) return false;
            }
            return true;
        }

        private bool MatchesCapturedFuel(ItemEntry entry, ushort index, Transform boat,
            Dictionary<uint, ItemManifestDto> rows, DeckFuelProof prior) =>
            TryMatchDeckFuel(entry, index, boat, prior.FuelRow, rows, out var actual) &&
            ReferenceEquals(prior.Fuel, actual.Fuel) && ReferenceEquals(prior.Stove, actual.Stove) &&
            prior.FuelId == actual.FuelId && prior.StoveId == actual.StoveId &&
            prior.FuelRevision == actual.FuelRevision && prior.StoveRevision == actual.StoveRevision;

        internal enum DeckStateEvidence : byte { Unknown, Confirmed, Conflict }

        private static bool DescribesDeckRow(ItemStateMsg state, ItemManifestDto row) =>
            state != null && row.ItemRevision != 0 && state.InstanceId == (int)row.ItemId &&
            state.PrefabIndex == row.PrefabIndex && state.Revision == row.ItemRevision && state.Sold &&
            state.HolderNetId == 0 && state.InventorySlot < 0 && state.CrateId == 0 && state.CargoPort < 0;

        /// <summary>What an item state says about one saved stove (<paramref name="stoveId"/> 0) or the log in it.
        /// Only a state of exactly the saved revision counts: a leader keeps the state it received before its own
        /// newer changes, and those are recorded in the state it authored.</summary>
        internal static DeckStateEvidence ReadDeckEvidence(ItemStateMsg applied, ItemStateMsg authored, ushort index,
            ItemManifestDto row, int stoveId)
        {
            bool Binds(ItemStateMsg state) => DescribesDeckRow(state, row) && (stoveId == 0
                ? state.Details?.HasStove == true
                : SaysFuelInserted(state, row) && state.Details.FuelStoveId == stoveId);
            if (applied != null && applied.Revision == row.ItemRevision)
                return Binds(applied) && applied.Frame == CoordFrame.Boat && applied.BoatIndex == index
                    ? DeckStateEvidence.Confirmed : DeckStateEvidence.Conflict;
            // The authored state can be a semantic sample without a pose, so its frame proves nothing. The live
            // support check covers the hull.
            return Binds(authored) ? DeckStateEvidence.Confirmed : DeckStateEvidence.Unknown;
        }

        private static bool SaysFuelInserted(ItemStateMsg state, ItemManifestDto row) =>
            state != null && state.Revision == row.ItemRevision &&
            state.Details?.HasFuel == true && state.Details.FuelInserted;

        /// <summary>The ledger is not told about this client's own changes, so an older or missing row is normal.
        /// Only a row of this revision or newer that puts the item elsewhere disproves the saved placement.</summary>
        internal static bool LedgerContradictsDeck(ClientItemLedger ledger, ushort index, ItemManifestDto row) =>
            ledger != null && ledger.TryGet(row.ItemId, out var saved) && (saved.IsTombstone ||
                saved.Revision >= row.ItemRevision && (saved.BoatIndex != index || saved.ParentItemId != 0));

        private bool MatchesDeckReplica(ItemEntry entry, ItemManifestDto row, bool requireRevision = true)
        {
            var item = entry?.Item;
            return item != null && entry.InstanceId == (int)row.ItemId &&
                (requireRevision ? entry.Revision == row.ItemRevision : ConfirmedHandoverRevision(entry.InstanceId) <= row.ItemRevision) &&
                entry.PrefabIndex == row.PrefabIndex && IsCurrentItemEntry(entry) && item.gameObject.activeInHierarchy &&
                item.held == null && !LocalHand(item) && entry.HolderNetId == 0 && entry.InventorySlot < 0 &&
                !entry.PendingDrop && !entry.PendingDropHandover && !entry.NativeContainerReplica &&
                !_localHeld.ContainsKey(item) && !_hiddenVisuals.ContainsKey(item) && !IsOperationCreated(item) &&
                !InPersonalInventory(item) && CrateIdOf(entry) == 0 && CargoPortOf(item) < 0;
        }

        // A stove or hook can itself be nailed. Its own manifest row must identify
        // the live support on this hull, even when it is absent from LiveItems.
        private bool MatchesDeckSupport(ShipItem support, Transform boat, Dictionary<uint, ItemManifestDto> rows,
            out ItemEntry parent, out ItemManifestDto row, bool requireRevision = true)
        {
            parent = null;
            row = null;
            int id = InstanceIdOf(support);
            return id > 0 && !_tombstones.Contains(id) && rows.TryGetValue((uint)id, out row) &&
                ConfirmedHandoverRevision(id) <= row.ItemRevision &&
                _byInstanceId.TryGetValue(id, out parent) && parent.Item == support &&
                MatchesDeckReplica(parent, row, requireRevision) && support.currentActualBoat == boat && support.transform.parent == boat;
        }

        private bool TryMatchDeckFuel(ItemEntry entry, ushort index, Transform boat, ItemManifestDto row,
            Dictionary<uint, ItemManifestDto> rows, out DeckFuelProof proof, bool requireRevision = true)
        {
            proof = default;
            if (!MatchesDeckReplica(entry, row, requireRevision) || entry.Item.nailed || row.Nailed ||
                !ItemComponents.TryGetBoundFuelStove(entry.Item, out var stove) ||
                !MatchesDeckSupport(stove, boat, rows, out var parent, out var stoveRow, requireRevision)) return false;
            // Vanilla FreezeItem disables the proxy without necessarily setting inStove
            // or running Start. The stove owns the support, not the log's old boat pointer.
            var proxy = entry.Item.itemRigidbodyC;
            if (proxy == null || proxy.gameObject.activeSelf || proxy.GetCurrentBox() != null ||
                proxy.GetCurrentInventorySlot() != null) return false;

            var fuelEvidence = ReadDeckEvidence(entry.AppliedRemoteState, entry.LastSemantic, index, row, parent.InstanceId);
            var stoveEvidence = ReadDeckEvidence(parent.AppliedRemoteState, parent.LastSemantic, index, stoveRow, 0);
            if (fuelEvidence == DeckStateEvidence.Conflict || stoveEvidence == DeckStateEvidence.Conflict) return false;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (LedgerContradictsDeck(ledger, index, row) || LedgerContradictsDeck(ledger, index, stoveRow) ||
                !ItemComponents.MatchesFuelSocket(stove, entry.Item.transform.localPosition)) return false;
            if ((fuelEvidence == DeckStateEvidence.Unknown || stoveEvidence == DeckStateEvidence.Unknown) &&
                !ItemComponents.MatchesFuelSocket(stove, SavedFuelSocket(row, stoveRow)))
                return false;

            proof = new DeckFuelProof(entry.Item, stove, row, stoveRow);
            return true;
        }

        private static Vector3 SavedFuelSocket(ItemManifestDto fuel, ItemManifestDto stove) =>
            Quaternion.Inverse(WorldPortCatalog.NormalizeOrIdentity(stove.LocalRot)) * (fuel.LocalPos - stove.LocalPos);

        private static DeckItemPoseDto FindFuelPose(DeckItemPoseDto[] poses, uint id)
        {
            if (poses != null)
                foreach (var pose in poses)
                    if (pose != null && pose.ItemId == id) return pose;
            return null;
        }

        // Database fallbacks never carry velocity. A matching, displaced, moving Final therefore came
        // from the previous simulator's loose-body capture, not from inference about a nearby stove.
        private bool ShowsMovingFuel(ItemEntry entry, ushort index, Transform boat, ShipItemStove stove,
            ItemManifestDto row, Dictionary<uint, ItemManifestDto> rows, DeckItemPoseDto pose)
        {
            if (pose == null || row.ItemRevision == 0 || row.Nailed || entry.Item.nailed ||
                pose.ItemId != row.ItemId || pose.PrefabIndex != row.PrefabIndex || pose.ItemRevision != row.ItemRevision ||
                DedicatedItemPolicy.DeckPositionMatches((pose.LocalPos - row.LocalPos).sqrMagnitude) ||
                !LeaderPromotionPhysicsPolicy.HasHandoverVelocity(pose.LinearVel.sqrMagnitude, pose.AngularVel.sqrMagnitude) ||
                entry.AppliedRemoteState?.Revision > row.ItemRevision || entry.LastSemantic?.Revision > row.ItemRevision ||
                !MatchesDeckReplica(entry, row, requireRevision: false) ||
                !MatchesDeckSupport(stove, boat, rows, out _, out var stoveRow, requireRevision: false)) return false;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            return !LedgerContradictsDeck(ledger, index, row) && !LedgerContradictsDeck(ledger, index, stoveRow);
        }

        /// <summary>Undo native self-insertion on load when the saved row is outside the socket, or
        /// when an exact moving Final disproves an otherwise plausible saved socket.</summary>
        private bool EjectMisplacedFuel(ItemEntry entry, ushort index, Transform boat, Transform body, ItemManifestDto row,
            Dictionary<uint, ItemManifestDto> rows, DeckItemPoseDto pose)
        {
            var item = entry.Item;
            if (entry.PrefabIndex != row.PrefabIndex || item.held != null || LocalHand(item) ||
                SaysFuelInserted(entry.AppliedRemoteState, row) || SaysFuelInserted(entry.LastSemantic, row) ||
                !ItemComponents.TryGetBoundFuelStove(item, out var stove)) return false;
            Vector3 saved = rows.TryGetValue((uint)Math.Max(0, InstanceIdOf(stove)), out var stoveRow)
                ? SavedFuelSocket(row, stoveRow)
                : stove.transform.InverseTransformPoint(body.TransformPoint(row.LocalPos));
            bool moving = ShowsMovingFuel(entry, index, boat, stove, row, rows, pose);
            if (ItemComponents.MatchesFuelSocket(stove, saved) && !moving) return false;
            return ReleaseFuelAt(entry, body, moving ? pose.LocalPos : row.LocalPos, moving ? pose.LocalRot : row.LocalRot);
        }

        private static bool ReleaseFuelAt(ItemEntry entry, Transform body, Vector3 localPos, Quaternion localRot)
        {
            var item = entry.Item;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                var details = ItemComponents.Capture(item);
                details.FuelInserted = details.FuelLit = false;
                details.FuelStoveId = 0;
                ItemComponents.Apply(item, details);
                var fuel = item.GetComponent<StoveFuel>();
                // The remembered contact would insert it again before physics reports the exit.
                ItemComponents.Set(fuel, "enteredTrigger", null);
                ItemComponents.Set(fuel, "clickedTrigger", null);
                // Stay out of the socket while another item or the physics proxy is still loading.
                item.transform.SetPositionAndRotation(body.TransformPoint(localPos),
                    body.rotation * WorldPortCatalog.NormalizeOrIdentity(localRot));
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
            }
            // States about the removed binding must not demand it on the next try.
            entry.AppliedRemoteState = entry.LastSemantic = null;
            return !ItemComponents.InStove(item);
        }

        /// <summary>True when an item held at this body-local point agrees with the handover. A pose that does not
        /// repeat the saved row is a loose item of the previous simulator, wherever its row was.</summary>
        internal static bool SavedPlacementHolds(DeckItemPoseDto pose, ItemManifestDto row, Vector3 heldAt) =>
            pose.RepeatsStationaryDeckRow(row) && DedicatedItemPolicy.DeckPositionMatches((heldAt - row.LocalPos).sqrMagnitude);

        /// <summary>The game hangs a loading lamp on any hook it touches and seats a pot in any cook slot it touches,
        /// then holds it there every frame, so restoring the saved pose alone never helps. When the handover reports
        /// this item as loose somewhere else, takes it off so that it is restored there.</summary>
        private bool ReleaseMisplacedAttachment(ItemEntry entry, Transform body, ItemManifestDto row, DeckItemPoseDto pose)
        {
            var item = entry?.Item;
            var proxy = item != null ? item.itemRigidbodyC : null;
            if (proxy == null || BlocksNativeLampLegacyItem(entry.InstanceId) || entry.PrefabIndex != row.PrefabIndex ||
                item.nailed || item.held != null || LocalHand(item) || InPersonalInventory(item) ||
                ItemComponents.InStove(item) || CrateIdOf(entry) != 0 || CargoPortOf(item) >= 0) return false;
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                if (IsHanging(item))
                {
                    var hook = ReadVanillaLampSocketClaim(item);
                    if (hook == null || HasVerifiedNativeLampHook(item, hook) &&
                        SavedPlacementHolds(pose, row, body.InverseTransformPoint(NativeHangPosition(hook)))) return false;
                    DisconnectHangable(item);
                }
                else
                {
                    var cook = item.GetComponent<CookableFood>();
                    if (cook == null || !proxy.inStove) return false;
                    var slot = cook.GetCurrentCookTrigger();
                    if (slot != null && slot.currentFood == cook &&
                        SavedPlacementHolds(pose, row, body.InverseTransformPoint(slot.transform.position))) return false;
                    ItemComponents.ClearCookBinding(item);
                    SetProxyAttached(item, false);
                }
                item.transform.SetPositionAndRotation(body.TransformPoint(row.LocalPos),
                    body.rotation * WorldPortCatalog.NormalizeOrIdentity(row.LocalRot));
                MoveProxyToItem(item, kinematic: true, Vector3.zero);
            }
            return true;
        }

        private static bool HasStaleLampHangFlags(ShipItem item) =>
            !item.nailed && item.GetComponent<HangableItem>() != null && !IsHanging(item) &&
            item.GetComponent<CookableFood>() == null && !ItemComponents.InStove(item) &&
            item.itemRigidbodyC != null && item.itemRigidbodyC.inStove;

        /// <summary>A lamp whose hook pointer had no joint (HangableItem sets it even on an occupied hook) is loose after
        /// the pointer is cleared. Hangs it on the free hook of its saved position, unless the previous simulator
        /// reports it elsewhere.</summary>
        private void RehangDeckLamps(Transform boat, Transform body, Dictionary<uint, ItemManifestDto> rows,
            DeckItemPoseDto[] poses)
        {
            foreach (var row in rows.Values)
            {
                int id = (int)row.ItemId;
                if (BlocksNativeLampLegacyItem(id) || _tombstones.Contains(id) || ConfirmedHandoverRevision(id) > row.ItemRevision ||
                    !_byInstanceId.TryGetValue(id, out var entry) || entry?.Item == null) continue;
                var item = entry.Item;
                if (row.Nailed || item.GetComponent<HangableItem>() == null || !MatchesDeckReplica(entry, row) ||
                    IsHanging(item) || IsProxyAttached(item) ||
                    item.currentActualBoat != boat || item.transform.parent != boat ||
                    HooksHangMoreCompat.VerifiedHook(item) != null ||
                    poses != null && Array.Exists(poses, p => p != null && p.ItemId == row.ItemId && !p.RepeatsStationaryDeckRow(row)))
                    continue;
                var hook = FindSavedLampHook(boat, body, rows, row.LocalPos);
                if (hook == null) continue;
                using (InteractionContext.Begin(InteractionSource.Baseline))
                {
                    SnapHangableToHook(item, hook);
                    try { TryReplayVanillaLampSocket(item, hook); }
                    catch (Exception e) { Plugin.Logger.LogWarning("[ItemSync] Handover lamp #" + id + ": " + e.Message); }
                }
            }
        }

        private ShipItemLampHook FindSavedLampHook(Transform boat, Transform body, Dictionary<uint, ItemManifestDto> rows,
            Vector3 lampPos)
        {
            foreach (var row in rows.Values)
                if (_byInstanceId.TryGetValue((int)row.ItemId, out var entry) && entry?.Item is ShipItemLampHook hook &&
                    IsVanillaLampSocket(hook) && MatchesDeckSupport(hook, boat, rows, out _, out _) &&
                    hook.itemRigidbodyC != null && hook.itemRigidbodyC.GetBody() != null &&
                    hook.itemRigidbodyC.GetComponent<ConfigurableJoint>() == null &&
                    DedicatedItemPolicy.DeckPositionMatches((body.InverseTransformPoint(NativeHangPosition(hook)) - lampPos).sqrMagnitude))
                    return hook;
            return null;
        }

        private bool MatchesCookSlot(ShipItem item, Transform boat, Dictionary<uint, ItemManifestDto> rows,
            Vector3 expected)
        {
            var cook = item.GetComponent<CookableFood>();
            var slot = cook != null ? cook.GetCurrentCookTrigger() : null;
            if (slot == null || slot.currentFood != cook ||
                !DedicatedItemPolicy.DeckPositionMatches((slot.transform.position - expected).sqrMagnitude)) return false;
            if (slot.stove != null)
                return slot.stove.slots != null && Array.IndexOf(slot.stove.slots, slot) >= 0 &&
                    MatchesDeckSupport(slot.stove, boat, rows, out _, out _);
            int id = VittlesCompat.PanId(slot);
            if (id == 0 && !VittlesCompat.TryGetSoakSlot(slot, out id, out _)) return false;
            return MatchesDeckSupport(FindByInstanceId(id), boat, rows, out _, out _);
        }

        // A database fallback can repeat a bound item as a stationary loose pose.
        // Verify the live relationship without moving or unlocking either endpoint.
        private bool MatchesBoundDeckAttachment(ItemEntry entry, Transform boat, Transform body, ItemManifestDto row,
            Dictionary<uint, ItemManifestDto> rows, out string reason)
        {
            reason = null;
            var item = entry.Item;
            if (!MatchesDeckReplica(entry, row) || item.currentActualBoat != boat || item.transform.parent != boat ||
                item.nailed || ItemComponents.InStove(item))
                return DeckBlocked(out reason, "attachment identity or placement", row.ItemId);
            var proxy = item.itemRigidbodyC;
            if (proxy == null || proxy.GetBody() == null || proxy.GetCurrentInventorySlot() != null ||
                proxy.GetCurrentBox() != null)
                return DeckBlocked(out reason, "attachment proxy unavailable or stored", row.ItemId);

            float distanceSq = (body.InverseTransformPoint(item.transform.position) - row.LocalPos).sqrMagnitude;
            if (IsHanging(item))
            {
                // ConnectJoint also sets inStove. LateUpdate clamps world Euler angles,
                // so a verified lamp can have a different deck-relative rotation.
                var hook = ReadVanillaLampSocketClaim(item);
                if (!proxy.attached || !HasVerifiedNativeLampHook(item, hook) ||
                    !MatchesDeckSupport(hook, boat, rows, out _, out _) ||
                    !DedicatedItemPolicy.DeckPositionMatches((body.InverseTransformPoint(NativeHangPosition(hook)) - row.LocalPos).sqrMagnitude) ||
                    !DedicatedItemPolicy.DeckPositionMatches(distanceSq))
                    return DeckBlocked(out reason, "lamp joint, hook or position", row.ItemId);
                return true;
            }
            if (proxy.inStove)
            {
                if (!proxy.attached || !MatchesCookSlot(item, boat, rows, body.TransformPoint(row.LocalPos)) ||
                    !DedicatedItemPolicy.DeckPositionMatches(distanceSq))
                    return DeckBlocked(out reason, "cook slot or position", row.ItemId);
                return true;
            }
            var modHook = HooksHangMoreCompat.VerifiedHook(item);
            if (modHook != null && !MatchesDeckSupport(modHook, boat, rows, out _, out _))
                return DeckBlocked(out reason, "unverified HooksHangMore holder", row.ItemId);
            if ((!proxy.attached && !HangingHammocksCompat.IsHung(item)) ||
                !DedicatedItemPolicy.WallProxyAligned(distanceSq,
                    Quaternion.Dot(Quaternion.Inverse(body.rotation) * item.transform.rotation,
                        WorldPortCatalog.NormalizeOrIdentity(row.LocalRot))))
                return DeckBlocked(out reason, "unattached or misaligned static replica", row.ItemId);
            return true;
        }

        private bool CanApplyDeckPose(ItemEntry entry, DeckItemPoseDto pose) =>
            entry?.Item != null && entry.PrefabIndex == pose.PrefabIndex &&
            entry.Item.gameObject.activeInHierarchy && !entry.Item.nailed &&
            !LocalHand(entry.Item) && !_localHeld.ContainsKey(entry.Item) &&
            !_hiddenVisuals.ContainsKey(entry.Item) && !IsOperationCreated(entry.Item) &&
            entry.Item.itemRigidbodyC != null && CanEnterPendingDynamic(entry.Item) && entry.Item.itemRigidbodyC.GetBody() != null;

        // LiveItems is a sparse pose overlay, NOT a manifest. Never spawn, delete,
        // alter ownership or release a proxy solely because a handover mentions it.
        internal bool ApplyHandoverDeckItems(Transform boat, DeckItemPoseDto[] poses, out string reason, bool restoreVelocity = false)
        {
            reason = null;
            if (poses == null || poses.Length == 0) return true;
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return DeckBlocked(out reason, "apply deck missing body");
            using (InteractionContext.Begin(InteractionSource.Baseline))
            {
                foreach (var pose in poses)
                {
                    if (pose == null || pose.ItemId == 0 || pose.ItemId > int.MaxValue ||
                        !_byInstanceId.TryGetValue((int)pose.ItemId, out ItemEntry entry) ||
                        !CanApplyDeckPose(entry, pose) ||
                        ConfirmedHandoverRevision(entry.InstanceId) > pose.ItemRevision) continue;
                    ShipItem item = entry.Item;
                    if (!restoreVelocity)
                    {
                        SetPuppet(entry, true);
                        // The server validated this exact ID against the authoritative deck.
                        // Restore its support before writing the body-local pose; a late
                        // native parent can still point to shore or a previous hull.
                        EnsureBoatParentState(item, BoatLocator.IndexOf(boat));
                        if (item.currentActualBoat != boat || item.transform.parent != boat ||
                            item.currentWalkCol == null) return DeckBlocked(out reason, "apply deck support", pose.ItemId);
                        ResetItemPose(entry);
                        item.transform.SetPositionAndRotation(body.TransformPoint(pose.LocalPos),
                            body.rotation * WorldPortCatalog.NormalizeOrIdentity(pose.LocalRot));
                        SyncBoatEmbarkTrigger(item);
                        entry.Revision = pose.ItemRevision;
                        entry.Gate.Clear();
                        entry.LastSemantic = null;
                        entry.HaveLast = entry.HasHostSentPose = false;
                    }
                    var proxy = item.GetItemRigidbody();
                    if (proxy == null) continue;
                    ComputeProxyPoseForItem(item, out Vector3 pos, out Quaternion rot);
                    var proxyTransform = proxy.transform;
                    if (!restoreVelocity || (proxyTransform.position-pos).sqrMagnitude > 1e-8f ||
                        Quaternion.Angle(proxyTransform.rotation,rot) > 0.01f)
                        proxyTransform.SetPositionAndRotation(pos, rot);
                    var rb = proxy.GetBody();
                    if (!restoreVelocity || rb == null) continue;
                    if (!rb.isKinematic && pose.LinearVel.sqrMagnitude == 0f && pose.AngularVel.sqrMagnitude == 0f && rb.IsSleeping())
                        continue; // a zero handoff is not a new drop; do not wake by writing zero to a sleeping body
                    if (rb.isKinematic)
                    {
                        if (!LeaderPromotionPhysicsPolicy.HasHandoverVelocity(pose.LinearVel.sqrMagnitude, pose.AngularVel.sqrMagnitude))
                            continue;
                        if (!CanUnlockHandoverVelocityBody(item, proxy))
                            continue;
                        SetKinematic(rb, false);
                    }
                    if (rb.isKinematic) continue;
                    Transform frame = item.currentWalkCol != null ? item.currentWalkCol : body;
                    rb.velocity = Vector3.ClampMagnitude(frame.TransformDirection(pose.LinearVel), MaxDropSpeed);
                    rb.angularVelocity = Vector3.ClampMagnitude(frame.TransformDirection(pose.AngularVel), rb.maxAngularVelocity);
                }
            }
            return true;
        }

        private static bool CanUnlockHandoverVelocityBody(ShipItem item, ItemRigidbody proxy)
        {
            if (item == null || proxy == null || !proxy.enabled) return false;
            if (proxy.debugForceKinematic || Debugger.debugForceKinematicBoat) return false;
            if (proxy.GetComponentInChildren<Collider>() == null) return false;
            ReadItemRigidbodyKinematicGuards(proxy, out bool outOfRange, out _);
            outOfRange = EffectiveOutOfRange(item, proxy, outOfRange);
            return LeaderPromotionPhysicsPolicy.CanMakeDynamicForHandoverVelocity(
                sold: item.sold,
                nailed: item.nailed,
                held: item.held != null || LocalHand(item),
                attached: proxy.attached,
                inStove: proxy.inStove || ItemComponents.InStove(item),
                hasCurrentBox: proxy.GetCurrentBox() != null,
                hasInventorySlot: proxy.GetCurrentInventorySlot() != null,
                inPersonalInventory: InPersonalInventory(item),
                holdsSleepingCargo: HoldsSleepingCargo(item),
                playing: GameState.playing,
                currentlyLoading: GameState.currentlyLoading,
                recovering: GameState.recovering,
                sleeping: GameState.sleeping || SleepPhysics.FreezeCargoActive,
                inBed: ScopedCargoFreeze.BedFreeze(item),
                inShipyard: ScopedCargoFreeze.ShipyardFreeze(item),
                kinematicItemsTimer: Debugger.kinematicItemsTimer,
                outOfRange: outOfRange);
        }

        internal void ReleaseHandoverDeckItems(Transform boat, DeckItemPoseDto[] poses)
        {
            if (boat == null) return;
            foreach (var entry in _items)
            {
                var item = entry.Item;
                if (item == null || item.currentActualBoat != boat || LocalHand(item) || entry.HolderNetId != 0 ||
                    PreserveStoredItemOnPromotion(entry)) continue;
                ReleaseNativeContainerReplica(entry);
                entry.HasHostSentPose = false;
                var irb = SafeItemRigidbody(item);
                if (ShouldSkipPromotionPhysics(item, irb)) continue;
                // Restore native interaction only after commit. Leave rigidbody kinematic
                // so vanilla ItemRigidbody.FixedUpdate() enforces all vanilla guards;
                // moving handover items are selectively unlocked in ApplyHandoverDeckItems below.
                SetPuppet(item, false, releaseToVanilla: true);
                RefreshNativeDeckRange(item, irb);
            }
            ApplyHandoverDeckItems(boat, poses, out _, restoreVelocity: true);
            QueueDeferredManifest();
            InvalidateLooseCache();
        }

        internal bool BlockHandoverItemMessage(INetMessage message)
        {
            bool handover = HandoverManifestHeld();
            if (!handover && NativeLampSession?.UsesNativeLampSockets != true) return false;
            bool IsHeld(int id) => BlocksNativeLampLegacyItem(id) ||
                handover && _byInstanceId.TryGetValue(id, out var item) && DeckAuthorityHeld(item);
            bool StateHeld(ItemStateMsg item) => item != null &&
                (DeckAuthorityHeld(item.BoatIndex) || IsHeld(item.InstanceId) || IsHeld(item.CrateId));
            switch (message)
            {
                case ItemStateMsg state: return StateHeld(state);
                case SpawnObjectMsg spawn when spawn.Kind == (byte)NetObjKind.Item:
                    return DeckAuthorityHeld(spawn.BoatIndex) || IsHeld(spawn.InstanceId) || IsHeld(spawn.CrateId);
                case DespawnObjectMsg despawn when despawn.Kind == (byte)NetObjKind.Item:
                    return handover && despawn.InstanceId == 0 || IsHeld(despawn.InstanceId);
                case ItemExtraStateMsg extra: return IsHeld(extra.InstanceId);
                case ItemOperationResultMsg operation:
                    foreach (var state in operation.Changed) if (StateHeld(state)) return true;
                    foreach (var created in operation.Created) if (StateHeld(created.State)) return true;
                    foreach (int id in operation.Consumed) if (IsHeld(id)) return true;
                    return false;
                default: return false;
            }
        }

        private readonly Dictionary<ShipItem, ushort> _pendingPickupReassert = new Dictionary<ShipItem, ushort>();
        private readonly Dictionary<int, DeferredRejectedDrop> _deferredRejectedDrops = new Dictionary<int, DeferredRejectedDrop>();
        private readonly List<int> _dropRetryIds = new List<int>();

        private sealed class DeferredRejectedDrop
        {
            internal ItemRequestMsg Request;
            internal ushort BoatIndex;
            internal float Deadline, RetryAt;
            internal int Attempts;
            internal bool InFlight;
        }

        // The game destroys an item as it is used, so a request refused during a handover has no
        // entry left to retry from. Without a second try the item stays in the world for the others.
        private sealed class ItemUse
        {
            internal ItemRequestMsg Request;
            internal ShipItem Item; // a bundle on a deck is destroyed only a physics step after its use
            internal float Deadline, RetryAt, Expires;
            internal bool Rejected, SentAsLeader, WasHeld;
            internal uint BoatGeneration;
        }

        private const float UseRetrySeconds = 10f;
        private readonly Dictionary<int, ItemUse> _itemUses = new Dictionary<int, ItemUse>();

        private void RememberUse(ShipItem item, ItemRequestMsg request)
        {
            if (request == null || !request.IsPhysicalConsumption || !SessionGateway.IsDedicatedPlaying) return;
            float now = Time.unscaledTime;
            _itemUses[request.InstanceId] = new ItemUse
            {
                Request = request, Item = item, Deadline = now + UseRetrySeconds,
                Expires = now + UseRetrySeconds + (HandoverCoordinator.ScopedFinalTimeoutMs + HandoverCoordinator.ScopedPrepareTimeoutMs) / 1000f,
                WasHeld = IsHandConsumable(item) || LocalHand(item) ||
                    _byItem.TryGetValue(item, out var entry) && entry.HolderNetId == SessionGateway.LocalNetId(),
                BoatGeneration = request.Frame == CoordFrame.Boat ? BoatGenerationBook.Session.Get(request.BoatIndex) : 0,
            };
        }

        internal enum UseStep : byte { Wait, Done, Resend, Destroy }

        // A new leader sends every deck item again as the fence opens, so a returned copy does not
        // settle a refused use: only its removal or someone taking the copy does. A player who became
        // the leader may never get an answer, so for them the returned copy alone proves the use was lost.
        internal static UseStep NextUseStep(bool settled, bool rejected, bool back, bool taken, bool leader, bool ready)
        {
            bool lost = rejected || leader && back;
            if (settled || lost && back && taken) return UseStep.Done;
            if (!lost || !ready) return UseStep.Wait;
            if (!leader) return UseStep.Resend;
            return back ? UseStep.Destroy : UseStep.Wait;
        }

        // A public hand is never replayed to its own holder. If elected after destruction,
        // ask the server once to settle that exact hand instead of waiting for a local copy.
        internal static bool RetryOwnHand(bool leader, bool gone, bool back, bool sentAsLeader) =>
            leader && gone && !back && !sentAsLeader;

        private void RetryRejectedUses()
        {
            if (_itemUses.Count == 0) return;
            float now = Time.unscaledTime;
            bool leader = SessionGateway.IsBubbleLeader();
            uint myNetId = SessionGateway.LocalNetId();
            List<int> done = null;
            List<ShipItem> used = null;
            foreach (var pair in _itemUses)
            {
                var use = pair.Value;
                bool back = _byInstanceId.TryGetValue(pair.Key, out var entry) && entry.Item != null && !ReferenceEquals(entry.Item, use.Item);
                bool taken = back && (entry.ParkedRemoteHand || entry.InventorySlot >= 0 ||
                    LocalHand(entry.Item) || InPersonalInventory(entry.Item) ||
                    entry.HolderNetId != 0 && entry.HolderNetId != myNetId);
                bool ownHand = use.WasHeld && RetryOwnHand(leader, use.Item == null, back, use.SentAsLeader);
                bool fenced = use.Request.Frame == CoordFrame.Boat && DeckAuthorityHeld(use.Request.BoatIndex) ||
                    back && DeckAuthorityHeld(entry);
                bool route = leader || SessionGateway.IsBubbleMember() && SessionGateway.IsGameplayConnected() &&
                    Runtime.CoopBehaviour.Instance?.Authority?.LeaderNetId > 0;
                // Scoped preparation alone may take 15s. Count the retry window from
                // the end of a known fence, not from the start of the handover.
                if (fenced || !route && use.Rejected) use.Deadline = now + UseRetrySeconds;
                bool ready = now >= use.RetryAt && !fenced && route;
                bool stale = use.Request.Frame == CoordFrame.Boat && BoatGenerationBook.Session.Get(use.Request.BoatIndex) != use.BoatGeneration ||
                    back && entry.PrefabIndex != use.Request.PrefabIndex;
                var step = NextUseStep(stale || now >= use.Deadline || now >= use.Expires || _tombstones.Contains(pair.Key),
                    use.Rejected, back, taken, leader, ready);
                if (step == UseStep.Resend || step == UseStep.Wait && ownHand && ready)
                {
                    // A new request ID distinguishes this attempt from a delayed refusal.
                    if (++_nextRequest == 0) ++_nextRequest;
                    use.Request.RequestId = _nextRequest;
                    use.Request.Tick = _clock.ServerTick;
                    use.Rejected = false;
                    use.SentAsLeader = leader;
                    SessionGateway.Send(use.Request, LiteNetLib.DeliveryMethod.ReliableOrdered);
                }
                else if (step != UseStep.Wait)
                {
                    (done ?? (done = new List<int>())).Add(pair.Key);
                    if (step == UseStep.Destroy) (used ?? (used = new List<ShipItem>())).Add(entry.Item);
                }
            }
            if (done != null) foreach (int id in done) _itemUses.Remove(id);
            if (used == null) return;
            // This player became the leader: finish the use here. Marked as consumed, like a member's
            // request, so that the registry sends the despawn.
            foreach (var item in used)
            {
                WakeSupportedItems(item);
                var previous = _consumingItem;
                _consumingItem = item;
                try { item.DestroyItem(); }
                catch (Exception ex) { Plugin.Logger.LogWarning("[ItemSync] Finish refused use: " + ex.Message); }
                finally { _consumingItem = previous; }
            }
            _consumeRefresh = true;
        }

        private void ClearDeckRecovery()
        {
            _itemUses.Clear();
            _pendingPickupReassert.Clear();
            _deferredRejectedDrops.Clear();
            _dropRetryIds.Clear();
            foreach (var e in _items)
                if (e != null)
                {
                    e.PendingInteraction = null;
                    e.ConfirmedLocalHand = false;
                    e.UnownedPoseResyncAt = 0f;
                }
        }

        public void OnVesselTransition(in VesselTransition tr)
        {
            if (tr.From != tr.To || tr.LeaderChanged || tr.HandoverPendingOnServer) CancelDeferredDeckVelocity(tr.BoatIndex);
            if (tr.To == VesselAuthorityMode.Unmanaged)
            {
                foreach (var pair in new List<KeyValuePair<ShipItem, ushort>>(_pendingPickupReassert))
                    if (pair.Value == tr.BoatIndex) _pendingPickupReassert.Remove(pair.Key);
                foreach (var pair in new List<KeyValuePair<int, DeferredRejectedDrop>>(_deferredRejectedDrops))
                    if (pair.Value.BoatIndex == tr.BoatIndex) _deferredRejectedDrops.Remove(pair.Key);
                foreach (var e in _items)
                {
                    if (e == null) continue;
                    if (e.UnownedPoseBoat == tr.BoatIndex) e.UnownedPoseResyncAt = 0f;
                    if (e.PendingInteraction?.Frame == CoordFrame.Boat && e.PendingInteraction.BoatIndex == tr.BoatIndex)
                        e.PendingInteraction = null;
                }
                return;
            }
            if (tr.From == VesselAuthorityMode.ActiveSimulated && tr.To == VesselAuthorityMode.Slaved)
            {
                Transform boat = BoatLocator.FindByIndex(tr.BoatIndex);
                if (boat == null) return;
                uint myNetId = SessionGateway.LocalNetId();
                var heldNow = HeldItem() as ShipItem;
                if (heldNow != null && !InPersonalInventory(heldNow) &&
                    (heldNow.currentActualBoat == boat || LocalPlayerBoat() == boat))
                {
                    if (_byItem.TryGetValue(heldNow, out var heldEntry))
                        heldEntry.ConfirmedLocalHand = false;
                    _localHeld[heldNow] = myNetId;
                    _pendingPickupReassert[heldNow] = tr.BoatIndex;
                }
                for (int i = 0; i < _items.Count; i++)
                {
                    ItemEntry e = _items[i];
                    if (e == null || e.Item == null || e.Item.currentActualBoat != boat) continue;
                    if (LocalHand(e.Item) || InPersonalInventory(e.Item) || e.InventorySlot >= 0) continue;
                    if (e.Item.nailed || ItemComponents.InStove(e.Item) || CrateIdOf(e) != 0) continue;
                    uint pendingReq = e.Gate.PendingRequest;
                    if (pendingReq != 0) e.Gate.Cancel(myNetId, pendingReq, myNetId);
                    e.Gate.ForgetPose();
                    e.PendingDrop = false;
                    e.PendingDropHandover = false;
                    if (e.HolderNetId == myNetId) SetHolder(e, 0);
                    SetPuppet(e, true);
                }
                OnPendingDynamicDemoted(tr.BoatIndex);
            }
        }

        internal bool DeckAuthorityHeld(ushort boatIndex)
        {
            if (boatIndex == BoatLocator.NoBoat || !SessionGateway.IsDedicatedActive) return false;
            var authority = Runtime.CoopBehaviour.Instance?.Authority;
            // The producer releases cargo during activation. Its first pose subsequently
            // opens the member request fence, which must not hold that release hostage.
            return SessionGateway.IsBubbleLeader()
                ? BoatSync.IsHandoverAwaitingSnapshot(boatIndex) || authority?.IsScopedLeasePending(boatIndex) == true
                : authority?.IsServerBoatFenced(boatIndex) == true;
        }

        internal void OnServerDeckFenceChanged(ushort boatIndex, uint bubbleId, uint bubbleEpoch, bool fenced)
        {
            var auth = Runtime.CoopBehaviour.Instance?.Authority;
            if (fenced && auth != null && auth.ActiveBubbleId == bubbleId && auth.ActiveBubbleEpoch == bubbleEpoch)
                CancelDeferredDeckVelocity(boatIndex);
            if (!fenced && auth != null && auth.ActiveBubbleId == bubbleId && auth.ActiveBubbleEpoch == bubbleEpoch)
            {
                FlushDeferredRejectedDrops(boatIndex);
                if (SessionGateway.IsBubbleLeader())
                {
                    ProcessPendingDynamic();
                    DrainDeferredAcceptedRequests();
                }
                else ProcessFollowerPendingDynamic();
            }
        }

        internal void OnServerItemRequestRejected(in ItemRequestRejectedFrame frame)
        {
            var auth = Runtime.CoopBehaviour.Instance?.Authority;
            uint myNetId = SessionGateway.LocalNetId();
            if (frame.Action == ItemAction.Consume && frame.Reason == ItemRejectReason.HandoverFence &&
                _itemUses.TryGetValue(frame.InstanceId, out var use) && use.Request.RequestId == frame.RequestId &&
                frame.BoatIndex == (use.Request.Frame == CoordFrame.Boat ? use.Request.BoatIndex : 0))
            {
                use.Rejected = true;
                use.SentAsLeader = false;
                use.RetryAt = Time.unscaledTime + 0.25f;
                return;
            }
            if (!IsClientSession || myNetId == 0 || frame.Reason != ItemRejectReason.HandoverFence ||
                frame.RequestId == 0 || frame.InstanceId <= 0 || auth == null ||
                auth.ActiveBubbleId != frame.BubbleId || auth.ActiveBubbleEpoch != frame.BubbleEpoch ||
                !_byInstanceId.TryGetValue(frame.InstanceId, out var e) || !IsCurrentItemEntry(e) || e.Item == null ||
                e.RequestBubble != frame.BubbleId || e.RequestEpoch != frame.BubbleEpoch ||
                e.LastLocalRequest != frame.RequestId || e.Gate.PendingRequest != frame.RequestId)
                return;
            var request = e.PendingInteraction;
            if (request == null || !request.IsInteraction || request.RequestId != frame.RequestId ||
                request.InstanceId != frame.InstanceId || request.PrefabIndex != e.PrefabIndex ||
                request.Action != frame.Action || frame.Action == ItemAction.Pose || frame.Action == ItemAction.AltHeld ||
                (request.Frame == CoordFrame.Boat ? request.BoatIndex : 0) != frame.BoatIndex ||
                (request.Frame == CoordFrame.Boat && e.RequestGeneration != BoatGenerationBook.Session.Get(request.BoatIndex)))
                return;
            e.Gate.Cancel(myNetId, frame.RequestId, myNetId);

            if (frame.Action == ItemAction.Pickup)
            {
                _pendingPickupReassert.Remove(e.Item);
                if (LocalHand(e.Item))
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        try { e.Item.held?.DropItem(); } catch { }
                    }
                }
                _localHeld.Remove(e.Item);
                if (e.HolderNetId == myNetId) SetHolder(e, 0);
                e.Gate.ForgetPose();
                return;
            }

            if (frame.Action == ItemAction.Drop)
            {
                e.PendingDrop = false;
                if (e.Item.held == null && !InPersonalInventory(e.Item) && e.HolderNetId == myNetId)
                {
                    float now = Time.unscaledTime;
                    if (!_deferredRejectedDrops.TryGetValue(e.InstanceId, out var drop))
                        _deferredRejectedDrops[e.InstanceId] = drop = new DeferredRejectedDrop
                        { Request = request, BoatIndex = frame.BoatIndex, Deadline = now + 10f };
                    drop.InFlight = false;
                    drop.RetryAt = now + 0.25f * drop.Attempts;
                }
            }
        }

        private void ForgetAcknowledgedInteraction(ItemEntry e, ItemStateMsg state, uint localPlayer)
        {
            if (state.Requester != localPlayer || state.RequestId == 0 ||
                e.PendingInteraction?.RequestId != state.RequestId) return;
            e.PendingInteraction = null;
            _deferredRejectedDrops.Remove(e.InstanceId);
        }

        private void FlushDeferredRejectedDrops(ushort changedBoat = 0)
        {
            if (_deferredRejectedDrops.Count == 0 || !SessionGateway.IsGameplayConnected()) return;
            var auth = Runtime.CoopBehaviour.Instance.Authority;
            uint myNetId = SessionGateway.LocalNetId();
            float now = Time.unscaledTime;
            _dropRetryIds.Clear();
            foreach (var pair in _deferredRejectedDrops)
                if (changedBoat == 0 || pair.Value.BoatIndex == changedBoat) _dropRetryIds.Add(pair.Key);
            for (int i = 0; i < _dropRetryIds.Count; i++)
            {
                int id = _dropRetryIds[i];
                if (!_deferredRejectedDrops.TryGetValue(id, out var drop)) continue;
                var request = drop.Request;
                if (!_byInstanceId.TryGetValue(id, out var e) || !IsCurrentItemEntry(e) || e.Item == null ||
                    !ReferenceEquals(e.PendingInteraction, request) || e.LastLocalRequest != request.RequestId ||
                    e.Item.held != null || InPersonalInventory(e.Item) || e.HolderNetId != myNetId ||
                    e.InventorySlot >= 0 || IsBeltProjectionPending(id) || _pendingBeltWithdrawals.Contains(e.Item))
                {
                    _deferredRejectedDrops.Remove(id);
                    continue;
                }
                if (drop.InFlight && e.Gate.PendingRequest == request.RequestId) continue;
                if (drop.InFlight || now >= drop.Deadline || drop.Attempts >= 3 || auth.IsBubbleLeader ||
                    !_hostIds.Contains(id) || (drop.BoatIndex != 0 && (!auth.DrivesRemoteBoat(drop.BoatIndex) ||
                    e.RequestGeneration != BoatGenerationBook.Session.Get(drop.BoatIndex))))
                {
                    _deferredRejectedDrops.Remove(id);
                    SetHolder(e, 0);
                    e.Gate.ForgetPose();
                    if (!auth.IsBubbleLeader) _bootstrapMembershipResync.Queue();
                    continue;
                }
                if (now < drop.RetryAt || auth.LeaderNetId == 0 || DeckAuthorityHeld(drop.BoatIndex) ||
                    DeckAuthorityHeld(e)) continue;
                // Preserve the original placement, velocity, attachment and item revision.
                // A new request ID distinguishes this attempt from delayed rejections.
                if (++_nextRequest == 0) ++_nextRequest;
                request.RequestId = e.LastLocalRequest = _nextRequest;
                request.Tick = _clock.ServerTick;
                e.RequestBubble = auth.ActiveBubbleId;
                e.RequestEpoch = auth.ActiveBubbleEpoch;
                e.Gate.Begin(request.RequestId);
                drop.Attempts++;
                drop.InFlight = true;
                SessionGateway.Send(request, LiteNetLib.DeliveryMethod.ReliableOrdered);
            }
            _dropRetryIds.Clear();
        }

        private bool DeckAuthorityHeld(ItemEntry entry) => entry?.Item != null &&
            (DeckAuthorityHeld(entry.Item) || entry.RemotePose?.Frame == CoordFrame.Boat && DeckAuthorityHeld(entry.RemotePose.BoatIndex));

        internal bool DeckAuthorityHeld(ShipItem item)
        {
            if (item == null) return false;
            if (_pendingDedicatedBootstrapSpawns.Count != 0 && _byItem.TryGetValue(item, out var entry) &&
                PlacementPending(entry)) return true;
            if (!SessionGateway.IsDedicatedActive) return false;
            if (LocalHand(item) && DeckAuthorityHeld(BoatLocator.IndexOf(LocalPlayerBoat()))) return true;
            var hull = ItemSupportBoat(item);
            if (hull != null && DeckAuthorityHeld(BoatLocator.IndexOf(hull))) return true;
            // While a moved log's old ledger placement is still in flight, respect both cuts.
            return item.currentActualBoat != null && item.currentActualBoat != hull &&
                ItemComponents.TryGetBoundFuelStove(item, out _) &&
                DeckAuthorityHeld(BoatLocator.IndexOf(item.currentActualBoat));
        }

        private bool HandoverManifestHeld()
        {
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            return SessionGateway.IsDedicatedActive && SessionGateway.IsBubbleLeader() && dedicated != null &&
                (dedicated.Bubbles.HasPendingVesselHandover || dedicated.Handovers.HasPendingVesselHandover);
        }
    }
}

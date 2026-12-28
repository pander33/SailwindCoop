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
        internal void ReleaseAdminMoveDeckItems(Transform boat,DeckItemPoseDto[] poses)
        {
            if(boat==null||poses==null)return;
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
            ApplyHandoverDeckItems(boat,poses,restoreVelocity:true);
            QueueDeferredManifest();
            InvalidateLooseCache();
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

        internal readonly struct WarmDeckFuelProof
        {
            internal readonly ShipItem Fuel;
            internal readonly ShipItemStove Stove;
            internal readonly ItemManifestDto FuelRow, StoveRow;
            internal readonly uint FuelId, StoveId, FuelRevision, StoveRevision;

            internal WarmDeckFuelProof(ShipItem fuel, ShipItemStove stove, ItemManifestDto fuelRow, ItemManifestDto stoveRow)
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
            internal readonly Dictionary<uint, WarmDeckFuelProof> WarmFuel;

            internal HandoverDeckEvidence(ushort boatIndex, Dictionary<uint, ItemManifestDto> rows,
                Dictionary<uint, WarmDeckFuelProof> warmFuel)
            {
                BoatIndex = boatIndex;
                Rows = rows;
                WarmFuel = warmFuel;
            }
        }

        internal bool ReconcileHandoverDeck(ushort index, Transform boat, ItemManifestDto[] deck,
            out HandoverDeckEvidence reconciled)
        {
            reconciled = null;
            if (deck == null || !_baselineReady || BoatSync.ResolveSaveableBody(boat) == null ||
                NativeLampSession?.CanReconcileNativeFixtureDeck == false) return false;
            var rows = new Dictionary<uint, ItemManifestDto>(deck.Length);
            foreach (var row in deck)
            {
                if (row == null || row.ItemId == 0 || row.ItemId > int.MaxValue || rows.ContainsKey(row.ItemId))
                    return false;
                rows.Add(row.ItemId, row);
            }
            var warmFuel = new Dictionary<uint, WarmDeckFuelProof>();
            foreach (var row in deck)
            {
                int id = (int)row.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > row.ItemRevision ||
                    !_byInstanceId.TryGetValue(id, out var entry) || !(entry.Item is ShipItemStoveFuel item) ||
                    item == null || (!ItemComponents.InStove(item) && entry.AppliedRemoteState?.Details?.FuelInserted != true))
                    continue;

                // The cold reconciler assigns manifest revisions to existing scene objects. They
                // cannot attest which stove was attached before that assignment. Only an already
                // applied, exact-revision state from the remote authority proves this warm link.
                if (!TryMatchWarmDeckFuel(entry, index, boat, row, rows, out var proof)) return false;
                warmFuel.Add(row.ItemId, proof);
            }
            ReconcileColdWakeupDeckItems(index, boat, deck, handoverRestore: true);
            foreach (var row in deck)
            {
                int id = (int)row.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > row.ItemRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var item) || item?.Item == null ||
                    item.PrefabIndex != row.PrefabIndex) return false;
                if (warmFuel.TryGetValue(row.ItemId, out var proof))
                {
                    if (!MatchesCapturedWarmFuel(item, index, boat, rows, proof)) return false;
                    continue;
                }
                if (item.Item.currentActualBoat != boat || item.Item.transform.parent != boat ||
                    item.Item.itemRigidbodyC == null || item.Item.itemRigidbodyC.GetBody() == null) return false;
            }
            reconciled = new HandoverDeckEvidence(index, rows, warmFuel);
            return true;
        }

        internal bool HandoverDeckReady(Transform boat, DeckItemPoseDto[] poses, HandoverDeckEvidence reconciled)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null || reconciled == null) return false;
            if ((poses == null || poses.Length == 0) && reconciled.WarmFuel.Count == 0) return true;
            RefreshItems(force: true);

            // A real Final may omit all bound fuel from LiveItems. The warm proof still
            // has to be valid at takeover, not just at manifest reconcile.
            foreach (var pair in reconciled.WarmFuel)
            {
                int id = (int)pair.Key;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > pair.Value.FuelRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var entry) ||
                    !MatchesCapturedWarmFuel(entry, reconciled.BoatIndex, boat, reconciled.Rows, pair.Value))
                    return false;
            }
            if (poses == null) return true;
            foreach (var pose in poses)
            {
                if (pose == null || pose.ItemId == 0 || pose.ItemId > int.MaxValue) continue;
                int id = (int)pose.ItemId;
                if (_tombstones.Contains(id) || ConfirmedHandoverRevision(id) > pose.ItemRevision) continue;
                if (!_byInstanceId.TryGetValue(id, out var entry)) return false;
                if (reconciled.WarmFuel.TryGetValue(pose.ItemId, out var proof))
                {
                    // The DB fallback may repeat the original stationary row, but it must
                    // never promote the already proven native child into a loose body.
                    if (!pose.RepeatsStationaryDeckRow(proof.FuelRow)) return false;
                    continue;
                }
                if (CanApplyDeckPose(entry, pose)) continue;
                if (!reconciled.Rows.TryGetValue(pose.ItemId, out var row) || !pose.RepeatsStationaryDeckRow(row) ||
                    !MatchesBoundDeckAttachment(entry, boat, body, row)) return false;
            }
            return true;
        }

        private bool MatchesCapturedWarmFuel(ItemEntry entry, ushort index, Transform boat,
            Dictionary<uint, ItemManifestDto> rows, WarmDeckFuelProof prior) =>
            TryMatchWarmDeckFuel(entry, index, boat, prior.FuelRow, rows, out var actual) &&
            ReferenceEquals(prior.Fuel, actual.Fuel) && ReferenceEquals(prior.Stove, actual.Stove) &&
            prior.FuelId == actual.FuelId && prior.StoveId == actual.StoveId &&
            prior.FuelRevision == actual.FuelRevision && prior.StoveRevision == actual.StoveRevision;

        private static bool MatchesAppliedDeckState(ItemStateMsg state, ushort index, ItemManifestDto row) =>
            state != null && row.ItemRevision != 0 && state.InstanceId == (int)row.ItemId &&
            state.PrefabIndex == row.PrefabIndex && state.Revision == row.ItemRevision &&
            state.Frame == CoordFrame.Boat && state.BoatIndex == index && state.Sold &&
            state.HolderNetId == 0 && state.InventorySlot < 0 && state.CrateId == 0 && state.CargoPort < 0;

        // These checks are intentionally conjunctive: geometry or prefab type alone is not
        // an identity or an accepted fuel-to-stove transition.
        private bool TryMatchWarmDeckFuel(ItemEntry entry, ushort index, Transform boat, ItemManifestDto row,
            Dictionary<uint, ItemManifestDto> rows, out WarmDeckFuelProof proof)
        {
            proof = default;
            var item = entry?.Item;
            if (item == null || entry.InstanceId != (int)row.ItemId || entry.Revision != Math.Max(1u, row.ItemRevision) ||
                entry.PrefabIndex != row.PrefabIndex || !item.gameObject.activeInHierarchy || item.nailed ||
                item.held != null || LocalHand(item) || entry.HolderNetId != 0 || entry.InventorySlot >= 0 ||
                entry.PendingDrop || entry.PendingDropHandover || entry.NativeContainerReplica ||
                _localHeld.ContainsKey(item) || _hiddenVisuals.ContainsKey(item) || _destroyingItems.Contains(item) ||
                IsOperationCreated(item) || InPersonalInventory(item) || CrateIdOf(entry) != 0 || CargoPortOf(item) >= 0 ||
                !IsCurrentItemEntry(entry) || !MatchesAppliedDeckState(entry.AppliedRemoteState, index, row) ||
                !ItemComponents.TryGetBoundFuelStove(item, out var stove)) return false;
            // Vanilla FreezeItem disables the proxy object without necessarily setting inStove.
            var proxy = item.itemRigidbodyC;
            if (proxy == null || proxy.gameObject.activeSelf || proxy.GetCurrentBox() != null ||
                proxy.GetCurrentInventorySlot() != null) return false;

            int stoveId = InstanceIdOf(stove);
            var binding = entry.AppliedRemoteState.Details;
            if (stoveId <= 0 || binding?.HasFuel != true || !binding.FuelInserted || binding.FuelStoveId != stoveId ||
                !rows.TryGetValue((uint)stoveId, out var stoveRow) ||
                !_byInstanceId.TryGetValue(stoveId, out var parent) || parent.Item != stove ||
                parent.PrefabIndex != stoveRow.PrefabIndex || parent.Revision != stoveRow.ItemRevision ||
                !IsCurrentItemEntry(parent) || !MatchesAppliedDeckState(parent.AppliedRemoteState, index, stoveRow) ||
                parent.AppliedRemoteState.Details?.HasStove != true ||
                stove.currentActualBoat != boat || !stove.transform.IsChildOf(boat) || !stove.gameObject.activeInHierarchy ||
                stove.held != null || LocalHand(stove) || parent.HolderNetId != 0 || parent.InventorySlot >= 0 ||
                parent.PendingDrop || parent.PendingDropHandover || parent.NativeContainerReplica ||
                _localHeld.ContainsKey(stove) || _hiddenVisuals.ContainsKey(stove) || _destroyingItems.Contains(stove) ||
                _tombstones.Contains(stoveId) || CrateIdOf(parent) != 0 || CargoPortOf(stove) >= 0) return false;

            proof = new WarmDeckFuelProof(item, stove, row, stoveRow);
            return true;
        }

        // Headless fallback does not always know the native attachment bit (notably
        // after a reload). A matching static replica is already projected by the
        // verified manifest; it must NOT become a loose body just to pass takeover.
        private bool MatchesBoundDeckAttachment(ItemEntry entry, Transform boat, Transform body, ItemManifestDto row)
        {
            var item = entry?.Item;
            if (item == null || entry.PrefabIndex != row.PrefabIndex || entry.Revision != row.ItemRevision ||
                !item.gameObject.activeInHierarchy || item.currentActualBoat != boat || item.transform.parent != boat ||
                item.nailed || item.held != null || LocalHand(item) || entry.HolderNetId != 0 || entry.InventorySlot >= 0 ||
                entry.PendingDrop || entry.PendingDropHandover || entry.NativeContainerReplica ||
                _localHeld.ContainsKey(item) || _hiddenVisuals.ContainsKey(item) || _destroyingItems.Contains(item) ||
                IsOperationCreated(item) || InPersonalInventory(item) || CrateIdOf(entry) != 0 ||
                CargoPortOf(item) >= 0 || ItemComponents.InStove(item)) return false;
            var proxy = item.itemRigidbodyC;
            if (proxy == null || proxy.GetBody() == null || !proxy.attached || proxy.inStove ||
                proxy.GetCurrentInventorySlot() != null || proxy.GetCurrentBox() != null) return false;
            return DedicatedItemPolicy.WallProxyAligned(
                (body.InverseTransformPoint(item.transform.position) - row.LocalPos).sqrMagnitude,
                Quaternion.Dot(Quaternion.Inverse(body.rotation) * item.transform.rotation,
                    WorldPortCatalog.NormalizeOrIdentity(row.LocalRot)));
        }

        private bool CanApplyDeckPose(ItemEntry entry, DeckItemPoseDto pose) =>
            entry?.Item != null && entry.PrefabIndex == pose.PrefabIndex &&
            entry.Item.gameObject.activeInHierarchy && !entry.Item.nailed &&
            !LocalHand(entry.Item) && !_localHeld.ContainsKey(entry.Item) &&
            !_hiddenVisuals.ContainsKey(entry.Item) && !IsOperationCreated(entry.Item) &&
            entry.Item.itemRigidbodyC != null && CanEnterPendingDynamic(entry.Item) && entry.Item.itemRigidbodyC.GetBody() != null;

        // LiveItems is a sparse pose overlay, NOT a manifest. Never spawn, delete,
        // alter ownership or release a proxy solely because a handover mentions it.
        internal bool ApplyHandoverDeckItems(Transform boat, DeckItemPoseDto[] poses, bool restoreVelocity = false)
        {
            if (poses == null || poses.Length == 0) return true;
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null) return false;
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
                            item.currentWalkCol == null) return false;
                        ResetItemPose(entry);
                        item.transform.SetPositionAndRotation(body.TransformPoint(pose.LocalPos),
                            body.rotation * WorldPortCatalog.NormalizeOrIdentity(pose.LocalRot));
                        entry.Revision = pose.ItemRevision;
                        entry.Gate.Clear();
                        entry.LastSemantic = null;
                        entry.HaveLast = entry.HasHostSentPose = false;
                    }
                    var proxy = item.GetItemRigidbody();
                    if (proxy == null) continue;
                    ComputeProxyPoseForItem(item, out Vector3 pos, out Quaternion rot);
                    proxy.transform.SetPositionAndRotation(pos, rot);
                    var rb = proxy.GetBody();
                    if (!restoreVelocity || rb == null) continue;
                    if (rb.isKinematic)
                    {
                        if (!LeaderPromotionPhysicsPolicy.HasHandoverVelocity(
                                pose.LinearVel.sqrMagnitude, pose.AngularVel.sqrMagnitude))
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
                sleeping: GameState.sleeping,
                inBed: GameState.inBed != null,
                inShipyard: GameState.currentShipyard != null,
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
            }
            ApplyHandoverDeckItems(boat, poses, restoreVelocity: true);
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

        private void ClearDeckRecovery()
        {
            _pendingPickupReassert.Clear();
            _deferredRejectedDrops.Clear();
            _dropRetryIds.Clear();
            foreach (var e in _items)
                if (e != null)
                {
                    e.PendingInteraction = null;
                    e.UnownedPoseResyncAt = 0f;
                }
        }

        public void OnVesselTransition(in VesselTransition tr)
        {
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
            if (!fenced && auth != null && auth.ActiveBubbleId == bubbleId && auth.ActiveBubbleEpoch == bubbleEpoch)
                FlushDeferredRejectedDrops(boatIndex);
        }

        internal void OnServerItemRequestRejected(in ItemRequestRejectedFrame frame)
        {
            var auth = Runtime.CoopBehaviour.Instance?.Authority;
            uint myNetId = SessionGateway.LocalNetId();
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

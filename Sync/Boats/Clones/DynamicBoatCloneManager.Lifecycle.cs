using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class DynamicBoatCloneManager
    {
        public static bool RemoveClone(int cloneSceneIndex, bool notifyNetwork = true)
        {
            if (!_clones.TryGetValue(cloneSceneIndex, out CloneEntry entry) || entry == null)
                return false;

            EnsureReflection();
            SaveLoadManager slm = SaveLoadManager.instance;
            SaveableObject[] currentObjects = slm != null && _slmCurrentObjects != null
                ? _slmCurrentObjects.GetValue(slm) as SaveableObject[]
                : null;
            var removedHorizons = new HashSet<BoatHorizon>();
            DestroyCloneEntry(entry, currentObjects, Refs.charController, removedHorizons, notifyNetwork);
            _clones.Remove(cloneSceneIndex);
            PruneHorizonSwitcher(removedHorizons);
            BoatLocator.ForceRescan();
            Plugin.Logger?.LogInfo("[BoatClone] Removed dynamic boat sceneIndex=" + cloneSceneIndex);
            return true;
        }

        public static void PruneClonesNotInManifests(ICollection<int> keepClonedSceneIndices, bool notifyNetwork = false)
        {
            if (ExpectedClones.RemoveWhere(i => keepClonedSceneIndices == null || !keepClonedSceneIndices.Contains(i)) > 0)
                BoatLocator.Invalidate();
            if (_clones.Count == 0)
                return;

            EnsureReflection();
            SaveLoadManager slm = SaveLoadManager.instance;
            SaveableObject[] currentObjects = slm != null && _slmCurrentObjects != null
                ? _slmCurrentObjects.GetValue(slm) as SaveableObject[]
                : null;
            CharacterController cc = Refs.charController;
            var toRemove = new List<int>();
            foreach (int idx in _clones.Keys)
            {
                if (keepClonedSceneIndices == null || !keepClonedSceneIndices.Contains(idx))
                    toRemove.Add(idx);
            }
            if (toRemove.Count == 0)
                return;

            var removedHorizons = new HashSet<BoatHorizon>();
            for (int i = 0; i < toRemove.Count; i++)
            {
                int idx = toRemove[i];
                if (_clones.TryGetValue(idx, out CloneEntry entry) && entry != null)
                    DestroyCloneEntry(entry, currentObjects, cc, removedHorizons, notifyNetwork);
                _clones.Remove(idx);
            }
            PruneHorizonSwitcher(removedHorizons);
            BoatLocator.ForceRescan();
        }

        public static void ReconcileClonesInPlace(IList<VesselRecord> vessels)
        {
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading)
                return;

            var keepIndices = new HashSet<int>();
            if (vessels != null)
            {
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord vr = vessels[i];
                    if (vr != null && vr.IsDynamicClone && vr.PrefabIndex > 0)
                        keepIndices.Add(vr.BoatIndex);
                }
            }

            PruneClonesNotInManifests(keepIndices);
            if (vessels == null)
                return;

            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr == null || !vr.IsDynamicClone || vr.PrefabIndex <= 0)
                    continue;

                EnsureVesselFromManifest(BuildManifestFromRecord(vr), forcePoseUpdate: true, forceAppearanceReconcile: true);
            }
        }

        private static VesselManifestDto BuildManifestFromRecord(VesselRecord vr) => new VesselManifestDto
        {
            VesselId = vr.VesselId,
            BoatIndex = vr.BoatIndex,
            Generation = vr.Generation,
            PrefabIndex = vr.PrefabIndex,
            RealPos = vr.RealPos,
            Rot = vr.Rot,
            PartLayout = (int[])(vr.PartLayout ?? Array.Empty<int>()).Clone(),
            HullColors = (int[])(vr.HullColors ?? Array.Empty<int>()).Clone(),
            RopeLengths = (float[])(vr.RopeLengths ?? Array.Empty<float>()).Clone(),
            RudderInput = vr.RudderInput,
            WheelLocked = vr.WheelLocked,
            Anchor = new AnchorSnapshotDto
            {
                Set = vr.AnchorSet,
                Held = vr.AnchorHeld,
                CurrentLength = vr.AnchorLength,
            },
            Damage = new BoatDamageDto
            {
                HullDamage = vr.HullDamage,
                WaterLevel = vr.WaterLevel,
                Oakum = vr.Oakum,
            },
            Moorings = vr.Moorings != null ? vr.Moorings.ToArray() : Array.Empty<MooringLinkDto>(),
            NeedsInitialDockMooring = vr.NeedsInitialDockMooring,
            OwnerCrewId = vr.OwnerCrewId,
            CustomName = vr.CustomName ?? "",
            PurchasePriceGold = vr.PurchasePriceGold,
            StarterSetPending = vr.StarterSetPending,
            HasCustomRig = vr.HasCustomRig,
            Sails = VesselRecord.CloneSails(vr.Sails),
            ModRig = vr.ModRig ?? "",
        };

        private static IList<VesselRecord> _activeReconcileVessels;

        public static void ReconcileVanillaVesselsInPlace(IList<VesselRecord> vessels)
        {
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading)
                return;
            EnsureReflection();
            SaveableObject[] objs = SaveLoadManager.instance.GetCurrentObjects();
            if (objs == null) return;

            var vanillaMap = new Dictionary<int, VesselRecord>();
            if (vessels != null)
            {
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord vr = vessels[i];
                    if (vr == null || vr.BoatIndex <= 0 || vr.IsDynamicClone)
                        continue;
                    vanillaMap[vr.BoatIndex] = vr;
                }
            }

            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;
            int limit = Math.Min(FirstClonedSceneIndex, objs.Length);
            IList<VesselRecord> prevReconcile = _activeReconcileVessels;
            _activeReconcileVessels = vessels;
            try
            {
                for (int sceneIdx = 1; sceneIdx < limit; sceneIdx++)
                {
                    SaveableObject so = objs[sceneIdx];
                    if (so == null || IsClonedSceneIndex(sceneIdx) || IsExpectedClone(sceneIdx)) continue;
                    PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                    if (pb == null || pb.isHouse) continue;
                    TryCaptureLateVanillaHome((ushort)sceneIdx, so);

                    if (vanillaMap.TryGetValue(sceneIdx, out VesselRecord vr) && vr != null)
                    {
                        if (vr.IsStored)
                        {
                            HideStoredVanillaVessel((ushort)sceneIdx, so, pb, shipyard, notifyNetwork: false);
                            continue;
                        }
                        HouseDoorSync.ResetVanillaCabin((ushort)sceneIdx, so, vr.VesselId);
                        UnhideStoredVanillaVessel((ushort)sceneIdx, so);
                        ApplyVesselAppearanceAndDamage(
                            so,
                            vr.BoatIndex,
                            vr.Generation,
                            vr.PartLayout,
                            vr.HullColors,
                            vr.HasCustomRig,
                            vr.Sails,
                            vr.ModRig,
                            vr.WaterLevel,
                            vr.HullDamage,
                            vr.Oakum,
                            vr.Rot,
                            hasDamage: true,
                            resetUnspecifiedToDefault: true,
                            hidePurchaseUi: true,
                            purchasable: pb,
                            forceRebuild: true);
                        ApplyVesselPoseAndAnchor(so, vr.RealPos, vr.Rot, resetAnchorTransform: !vr.AnchorSet);
                    }
                    else
                    {
                        // Do not trust an old storage hide: the hull may have been sold while this peer was
                        // offline. The server names every hull still stored again once the join completes.
                        if (HasActiveStarterConflict((ushort)sceneIdx, so, vessels))
                        {
                            HideForBerthConflict((ushort)sceneIdx, so, pb, shipyard, notifyNetwork: false);
                        }
                        else
                        {
                            bool wasHidden = UnhideStoredVanillaVessel((ushort)sceneIdx, so, restoreToHomeBerth: !so.extraSetting);
                            if (so.extraSetting)
                                UnownAndResetVanillaVessel((ushort)sceneIdx, so, pb, shipyard, notifyNetwork: false);
                            else if (wasHidden)
                                ShipyardSync.SetPurchaseUiVisible(pb, true);
                        }
                    }
                }
            }
            finally
            {
                _activeReconcileVessels = prevReconcile;
            }
        }

        public static void ReconcileAllMooringsAndAnchorsInPlace(IList<VesselRecord> vessels)
        {
            EnsureReflection();
            BoatCloneMooringAnchorBinder.ReconcileAllInPlace(vessels);
            if (_conflictHiddenStarters.Count > 0)
                HideConflictingUnownedStarterVanillaVessels(vessels);
        }

        internal static void ReconcileJoinRefreshInPlace(IList<VesselRecord> vessels, Runtime.JoinRefreshPlan plan)
        {
            bool hasHiddenVanilla = _hiddenStoredVanillaBoats.Count > 0 || _conflictHiddenStarters.Count > 0;
            // Equal compares two server snapshots. Local sales and a cleared hold table
            // on reconnect can still leave an unowned copy of an unchanged vessel.
            if (!plan.HasAnyBoatChange && !hasHiddenVanilla && plan.Equal.Count == 0)
                return;
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready)
                throw new InvalidOperationException("Cannot reconcile boats without a loaded scene.");

            EnsureReflection();
            SaveableObject[] objs = SaveLoadManager.instance.GetCurrentObjects();
            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;

            var byBoatIndex = new Dictionary<ushort, VesselRecord>();
            if (vessels != null)
            {
                for (int i = 0; i < vessels.Count; i++)
                {
                    VesselRecord vr = vessels[i];
                    if (vr != null && vr.BoatIndex != 0)
                        byBoatIndex[vr.BoatIndex] = vr;
                }
            }

            IList<VesselRecord> prevReconcile = _activeReconcileVessels;
            _activeReconcileVessels = vessels;
            try
            {
                // 1. Removed boats: destroy clones or unown/hide vanilla hulls.
                // Also drop stale storage hides for unregistered hulls that may have been sold while offline;
                // the server names every hull still stored again once the join completes.
                var removedVanilla = new List<ushort>(plan.Removed.Count + _hiddenStoredVanillaBoats.Count);
                for (int i = 0; i < plan.Removed.Count; i++)
                {
                    ushort idx = plan.Removed[i];
                    if (IsExpectedClone(idx) || IsClonedSceneIndex(idx))
                    {
                        RemoveClone(idx, notifyNetwork: false);
                        ExpectClone(idx, false);
                        continue;
                    }
                    removedVanilla.Add(idx);
                }
                int requiredRemovedCount = removedVanilla.Count;
                if (_hiddenStoredVanillaBoats.Count > 0)
                {
                    foreach (ushort idx in new List<ushort>(_hiddenStoredVanillaBoats.Keys))
                    {
                        if (!byBoatIndex.ContainsKey(idx) && !removedVanilla.Contains(idx))
                            removedVanilla.Add(idx);
                    }
                }
                for (int i = 0; i < removedVanilla.Count; i++)
                {
                    ushort idx = removedVanilla[i];
                    SaveableObject so = i < requiredRemovedCount
                        ? (objs != null && idx < objs.Length ? objs[idx] : null)
                        : RegisteredObject(idx);
                    PurchasableBoat pb = so != null ? so.GetComponent<PurchasableBoat>() : null;
                    if (pb == null || pb.isHouse)
                    {
                        if (i < requiredRemovedCount) throw new InvalidOperationException("Missing vanilla boat " + idx);
                        continue;
                    }
                    bool conflict = HasActiveStarterConflict(idx, so, vessels);
                    if (conflict)
                    {
                        HideForBerthConflict(idx, so, pb, shipyard, notifyNetwork: false);
                    }
                    else
                    {
                        bool wasHidden = UnhideStoredVanillaVessel(idx, so, restoreToHomeBerth: !so.extraSetting);
                        if (so.extraSetting)
                            UnownAndResetVanillaVessel(idx, so, pb, shipyard, notifyNetwork: false);
                        else if (wasHidden)
                            ShipyardSync.SetPurchaseUiVisible(pb, true);
                    }
                }

                // Hide conflicting unowned starter vanilla hulls before spawning newly added clones into those berths.
                HideConflictingUnownedStarterVanillaVessels(vessels);

                // A sold or hidden hull can be owned again yet still look Equal or Moved
                // relative to the initial bootstrap. Reapply ownership before the pose-only pass.
                List<ushort> wakeActive = null;
                for (int i = 0; i < plan.Moved.Count; i++)
                {
                    ushort idx = plan.Moved[i];
                    if (byBoatIndex.TryGetValue(idx, out VesselRecord vr) && !vr.IsDynamicClone &&
                        (vr.IsStored || IsHiddenStoredVanillaBoat(idx) || NeedsOwnershipRestore(objs, idx)))
                        (wakeActive ??= new List<ushort>()).Add(idx);
                }
                for (int i = 0; i < plan.Equal.Count; i++)
                {
                    ushort idx = plan.Equal[i];
                    if (byBoatIndex.TryGetValue(idx, out VesselRecord vr) && !vr.IsDynamicClone &&
                        (vr.IsStored || IsHiddenStoredVanillaBoat(idx) || NeedsOwnershipRestore(objs, idx)))
                        (wakeActive ??= new List<ushort>()).Add(idx);
                }

                // 2. Added, Changed, and hidden-active vanilla boats: full reconcile using existing helpers.
                ApplyJoinRefreshRebuildSet(plan.Added, byBoatIndex, objs);
                ApplyJoinRefreshRebuildSet(plan.Changed, byBoatIndex, objs);
                if (wakeActive != null)
                    ApplyJoinRefreshRebuildSet(wakeActive, byBoatIndex, objs);

                // 3. Moved-only boats: update pose without rebuilding appearance or rig.
                for (int i = 0; i < plan.Moved.Count; i++)
                {
                    ushort idx = plan.Moved[i];
                    if (wakeActive != null && wakeActive.Contains(idx))
                        continue;
                    VesselRecord vr = byBoatIndex[idx];
                    SaveableObject so = RegisteredObject(idx);
                    if (vr.IsDynamicClone && !OwnsRoot(idx, so))
                    {
                        EnsureVesselFromManifest(BuildManifestFromRecord(vr), forcePoseUpdate: true);
                        continue;
                    }
                    if (so == null) throw new InvalidOperationException("Missing moved boat " + idx);
                    ApplyVesselPoseAndAnchor(so, vr.RealPos, vr.Rot, resetAnchorTransform: !vr.AnchorSet);
                }

                if (_conflictHiddenStarters.Count > 0)
                    HideConflictingUnownedStarterVanillaVessels(vessels);
            }
            finally
            {
                _activeReconcileVessels = prevReconcile;
            }
        }

        private static bool HasActiveStarterConflict(ushort sceneIdx, SaveableObject so, IList<VesselRecord> vessels)
        {
            if (so == null || sceneIdx == 0 || IsClonedSceneIndex(sceneIdx))
                return false;
            if (BoatCloneMooringAnchorBinder.HasHomeBollardConflict(so))
                return true;
            if (vessels == null || !TryResolveVanillaHomeRealPos(sceneIdx, so, out Vector3 homeReal))
                return false;
            // Clearance is for a hull about to be reset or woken, not a reason to hide
            // an already visible stock boat when its neighbour merely passes the pier.
            bool returningStock = so.extraSetting || _conflictHiddenStarters.ContainsKey(sceneIdx) ||
                                  _hiddenStoredVanillaBoats.ContainsKey(sceneIdx);
            var bubbles = returningStock ? Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles : null;
            for (int vi = 0; vi < vessels.Count; vi++)
            {
                VesselRecord other = vessels[vi];
                if (other == null || other.IsStored || other.BoatIndex == sceneIdx) continue;
                float dx = other.RealPos.x - homeReal.x, dz = other.RealPos.z - homeReal.z;
                if (SameStarterBerth(dx, dz)) return true;
                if (!returningStock) continue;
                // The first fast-reconnect projection precedes RegisterBootstrapVessels. Use the
                // new snapshot even without an old body; the ordinary berth tick rechecks it live.
                if (SnapshotNeedsClearance(dx, dz, other.AnchorSet, other.Moorings, other.NeedsInitialDockMooring))
                    return true;

                // The refresh can restore the stock hull before it has moved the other bodies.
                // Keep clearance for a physical neighbour only if it still represents this record.
                if (bubbles != null && !other.VesselId.Equals(Guid.Empty) &&
                    bubbles.TryGetKnownVesselState(other.BoatIndex, out VesselManifestDto known) && known != null &&
                    known.VesselId.Equals(other.VesselId) && known.Generation == other.Generation &&
                    known.PrefabIndex == other.PrefabIndex)
                {
                    SaveableObject loaded = GetLoadedBerthBody(bubbles, known);
                    if (loaded != null && LoadedHullBlocksBerth(loaded, homeReal)) return true;
                }
            }
            return false;
        }

        private static bool SnapshotNeedsClearance(float dx, float dz, bool anchorSet, IList<MooringLinkDto> moorings, bool needsInitialDockMooring = false)
        {
            if (!WithinDepartureClearance(dx, dz) || anchorSet || needsInitialDockMooring) return false;
            if (moorings != null)
                foreach (var line in moorings)
                    if (line != null && line.IsActive) return false;
            return true;
        }

        private static SaveableObject GetLoadedBerthBody(BubbleClientController bubbles, VesselManifestDto vessel)
        {
            if (!CoordSpace.Ready || bubbles.IsPendingColdWakeup(vessel.BoatIndex)) return null;
            SaveableObject so = RegisteredObject(vessel.BoatIndex);
            if (so == null || !so.gameObject.activeSelf) return null;
            bool ownedBody = vessel.IsDynamicClone ? OwnsRoot(vessel.BoatIndex, so) : so.extraSetting;
            return ownedBody ? so : null;
        }

        private static bool LoadedHullBlocksBerth(SaveableObject loaded, Vector3 homeReal)
        {
            Vector3 real = CoordSpace.LocalToReal(loaded.transform.position);
            float dx = real.x - homeReal.x, dz = real.z - homeReal.z;
            // Neighbouring berths can be just 8 m apart. Only an unsecured hull needs the wider clearance.
            return SameStarterBerth(dx, dz) ||
                   (WithinDepartureClearance(dx, dz) && !BoatCloneMooringAnchorBinder.IsSecured(loaded));
        }

        private static bool HasLiveBerthConflict(ushort sceneIdx, SaveableObject so)
        {
            if (so == null || sceneIdx == 0 || IsClonedSceneIndex(sceneIdx))
                return false;
            if (BoatCloneMooringAnchorBinder.HasHomeBollardConflict(so))
                return true;
            if (!TryResolveVanillaHomeRealPos(sceneIdx, so, out Vector3 homeReal))
                return false;

            var bubbles = Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles;
            if (bubbles != null)
            {
                foreach (VesselManifestDto other in bubbles.KnownVesselStates)
                {
                    if (other == null || other.BoatIndex == 0 || other.BoatIndex == sceneIdx) continue;
                    SaveableObject loaded = GetLoadedBerthBody(bubbles, other);
                    if (loaded != null)
                    {
                        if (LoadedHullBlocksBerth(loaded, homeReal)) return true;
                        continue;
                    }
                    // A periodic check can run before a deferred cold wake. The manifest
                    // remains our evidence until the actual body is eligible for sampling.
                    float dx = other.RealPos.x - homeReal.x, dz = other.RealPos.z - homeReal.z;
                    if (SameStarterBerth(dx, dz) || SnapshotNeedsClearance(dx, dz, other.Anchor?.Set == true, other.Moorings, other.NeedsInitialDockMooring))
                        return true;
                }
            }
            return false;
        }

        private static bool NeedsOwnershipRestore(SaveableObject[] objects, ushort index)
            => objects != null && index < objects.Length && objects[index] != null &&
               (!objects[index].extraSetting ||
                VesselBodyHoldTable.Instance.IsHeldBy(objects[index].GetComponent<Rigidbody>(), BodyHoldOwner.Showroom));

        private static void ApplyJoinRefreshRebuildSet(IReadOnlyList<ushort> indices,
            Dictionary<ushort, VesselRecord> byBoatIndex, SaveableObject[] objs)
        {
            for (int i = 0; i < indices.Count; i++)
            {
                ushort idx = indices[i];
                VesselRecord vr = byBoatIndex[idx];
                if (vr.IsDynamicClone)
                {
                    if (vr.PrefabIndex <= 0 ||
                        !EnsureVesselFromManifest(BuildManifestFromRecord(vr), forcePoseUpdate: true, forceAppearanceReconcile: true))
                    {
                        // Only an occupied slot is deferred: a reload cannot free it. Any other
                        // failure must still fall back to a full reload.
                        SaveableObject occupant = RegisteredObject(idx);
                        if (occupant != null && !OwnsRoot(idx, occupant)) continue;
                        throw new InvalidOperationException("Failed to create refresh clone " + idx);
                    }
                    SaveableObject cloneSo = SaveLoadManager.instance.GetObject(idx);
                    if (cloneSo == null) throw new InvalidOperationException("Missing refresh clone " + idx);
                    BoatCloneMooringAnchorBinder.ReconcileVesselInPlace(idx, cloneSo, vr);
                    continue;
                }

                SaveableObject so = objs != null && idx < objs.Length ? objs[idx] : null;
                PurchasableBoat pb = so != null ? so.GetComponent<PurchasableBoat>() : null;
                if (pb == null || pb.isHouse) throw new InvalidOperationException("Missing vanilla boat " + idx);
                if (vr.IsStored)
                {
                    HideStoredVanillaVessel(idx, so, pb, Runtime.CoopBehaviour.Instance?.Shipyard, notifyNetwork: false);
                    continue;
                }
                HouseDoorSync.ResetVanillaCabin(idx, so, vr.VesselId);
                UnhideStoredVanillaVessel(idx, so);
                ApplyVesselAppearanceAndDamage(
                    so,
                    vr.BoatIndex,
                    vr.Generation,
                    vr.PartLayout,
                    vr.HullColors,
                    vr.HasCustomRig,
                    vr.Sails,
                    vr.ModRig,
                    vr.WaterLevel,
                    vr.HullDamage,
                    vr.Oakum,
                    vr.Rot,
                    hasDamage: true,
                    resetUnspecifiedToDefault: true,
                    hidePurchaseUi: true,
                    purchasable: pb,
                    forceRebuild: true);
                ApplyVesselPoseAndAnchor(so, vr.RealPos, vr.Rot, resetAnchorTransform: !vr.AnchorSet);
                BoatCloneMooringAnchorBinder.ReconcileVesselInPlace(idx, so, vr);
            }
        }

        internal static void UnownAndResetVanillaVessel(
            ushort boatIndex,
            SaveableObject so,
            PurchasableBoat pb,
            ShipyardSync shipyard,
            bool notifyNetwork = true)
        {
            if (so == null) return;
            EnsureReflection();
            _pendingHomeMoorings.Remove(boatIndex);
            bool conflict = _activeReconcileVessels != null
                ? HasActiveStarterConflict(boatIndex, so, _activeReconcileVessels)
                : HasLiveBerthConflict(boatIndex, so);
            if (conflict)
            {
                HideForBerthConflict(boatIndex, so, pb, shipyard, notifyNetwork: notifyNetwork);
                return;
            }
            if (IsHiddenStoredVanillaBoat(boatIndex))
                UnhideStoredVanillaVessel(boatIndex, so);
            ResetVanillaVesselCore(boatIndex, so, pb, shipyard, notifyNetwork: notifyNetwork, restoreToHomeBerth: true);
        }

        private static void ResetVanillaVesselCore(
            ushort boatIndex,
            SaveableObject so,
            PurchasableBoat pb,
            ShipyardSync shipyard,
            bool notifyNetwork,
            bool restoreToHomeBerth)
        {
            if (so == null) return;
            EnsureReflection();
            bool wasOwned = so.extraSetting;

            HouseDoorSync.ResetVanillaCabin(boatIndex, so);
            EvacuateAndDisembarkVessel(boatIndex, so.transform, null, notifyNetwork: notifyNetwork);
            MooringSync.ReleaseIncomingMoorings(boatIndex, so.transform);
            BoatCloneMooringAnchorBinder.UnmoorAndResetAnchor(boatIndex, so);

            if (restoreToHomeBerth || wasOwned)
            {
                ResetVanillaDamageAndFlooding(boatIndex, so);
                RestoreVanillaStockAppearanceAndRig(boatIndex, so);
                ReefAllSails(so);
            }

            if (restoreToHomeBerth)
            {
                RestoreVanillaToHomeBerthAndMoor(boatIndex, so);
            }

            if (shipyard != null)
                shipyard.UnownSceneVessel(so, pb);
            else
            {
                so.extraSetting = false;
                ShipyardSync.SetPurchaseUiVisible(pb, restoreToHomeBerth);
            }
            if (restoreToHomeBerth)
                ShowroomBoatGuard.EnsureHeldIfShowroom(Runtime.CoopBehaviour.Instance, so.transform, so.GetComponent<Rigidbody>());
            BoatGenerationBook.Session.Set(boatIndex, 0u);
        }

        private static void ResetVanillaDamageAndFlooding(ushort boatIndex, SaveableObject so)
        {
            if (so == null) return;
            so.extraValue = 0f;
            so.extraValue1 = 0f;
            so.extraValue2 = 1f;

            BoatDamage damage = so.GetComponent<BoatDamage>();
            if (damage == null) damage = so.GetComponentInChildren<BoatDamage>(true);
            if (damage != null)
            {
                damage.waterLevel = 0f;
                damage.hullDamage = 0f;
                damage.oakum = 1f;
                BoatDamageSync.ResetFlooding(so.transform, damage);
                damage.enabled = true;
            }
            Runtime.CoopBehaviour.Instance?.Damage?.ResetRemoteWaterLevel(boatIndex, 0f);
        }

        private static void RestoreVanillaStockAppearanceAndRig(ushort boatIndex, SaveableObject so)
        {
            if (so == null) return;
            if (!_prototypePool.TryGetStockRig(boatIndex, out StockRigSnapshot stockRig) || stockRig == null)
                return;

            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                BoatCustomParts parts = so.GetComponent<BoatCustomParts>();
                if (parts != null && parts.availableParts != null && stockRig.PartLayout != null && stockRig.PartLayout.Length > 0)
                {
                    int count = Math.Min(stockRig.PartLayout.Length, parts.availableParts.Count);
                    for (int i = 0; i < count; i++)
                    {
                        if (parts.availableParts[i] != null)
                            parts.availableParts[i].activeOption = stockRig.PartLayout[i];
                    }
                    for (int i = count; i < parts.availableParts.Count; i++)
                    {
                        if (parts.availableParts[i] != null)
                            parts.availableParts[i].activeOption = 0;
                    }
                    parts.RefreshParts();
                }

                BoatCustomColors colors = so.GetComponent<BoatCustomColors>();
                if (colors != null)
                {
                    int[] curColors = null;
                    try { curColors = colors.GetCurrentColors(); } catch { }
                    if (curColors != null)
                    {
                        int stockLen = stockRig.HullColors != null ? stockRig.HullColors.Length : 0;
                        int targetLen = Math.Max(5, Math.Max(curColors.Length, stockLen));
                        var arr = new int[targetLen];
                        for (int i = 0; i < targetLen; i++) arr[i] = -1;
                        if (stockLen > 0)
                            Array.Copy(stockRig.HullColors, arr, stockLen);
                        colors.LoadColors(arr);
                    }
                }

                if (stockRig.Sails != null && stockRig.Sails.Length > 0)
                    ApplyRigFromConfig(so, stockRig.Sails, stockRig.ModRig);
            }
        }

        private static void ReefAllSails(SaveableObject so)
        {
            if (so == null) return;
            RopeControllerSailReef[] reefs = BoatLocator.RigComponents<RopeControllerSailReef>(so.transform);
            if (reefs == null) return;
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                for (int i = 0; i < reefs.Length; i++)
                {
                    RopeControllerSailReef reef = reefs[i];
                    if (reef == null) continue;
                    ControlsSync.ApplyReplicatedRopeLength(reef, reef.reverseReefing ? 1f : 0f);
                }
            }
        }

        private static void ClearBoatPhysicsPaused(SaveableObject so)
        {
            if (so == null) return;
            try
            {
                BoatPhysicsSwitcher switcher = so.GetComponent<BoatPhysicsSwitcher>();
                if (switcher == null) switcher = so.GetComponentInChildren<BoatPhysicsSwitcher>(true);
                if (switcher != null)
                {
                    switcher.paused = false;
                    if (!switcher.enabled) switcher.enabled = true;
                }
            }
            catch { }
        }

        private static void RestoreVanillaToHomeBerthAndMoor(ushort boatIndex, SaveableObject so)
        {
            if (so == null) return;
            if (!so.gameObject.activeSelf)
                so.gameObject.SetActive(true);

            ClearBoatPhysicsPaused(so);

            Rigidbody rb = so.GetComponent<Rigidbody>();
            if (rb != null && !rb.isKinematic)
            {
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
            }

            _pendingHomeMoorings.Remove(boatIndex);
            if (!TryGetVanillaHomePose(boatIndex, out VanillaHomePose homePose) || !CoordSpace.Ready)
            {
                BoatCloneMooringAnchorBinder.AnchorInPlace(so);
                return;
            }
            ApplyVesselPoseAndAnchor(so, homePose.RealPos, homePose.Rot, resetAnchorTransform: true);
            Physics.SyncTransforms();
            if (!CoordSpace.Ready || !homePose.IsNear(CoordSpace.LocalToReal(so.transform.position)))
            {
                BoatCloneMooringAnchorBinder.AnchorInPlace(so);
                return;
            }
            if (!BoatCloneMooringAnchorBinder.MoorToNativeHomeBerthOrAnchor(so))
                _pendingHomeMoorings.Add(boatIndex);
        }

        internal static void DropHeldItemsForVessel(
            Transform body,
            Transform walkCol = null,
            bool forceAll = false,
            bool notifyNetwork = true)
        {
            if (forceAll)
            {
                ForcedHandDrop.DropAllLocalHeld(notifyNetwork);
                return;
            }

            Transform anchorObjTr = null;
            if (body != null)
            {
                if (walkCol == null)
                {
                    var embCol = body.GetComponentInChildren<BoatEmbarkCollider>(true);
                    if (embCol != null) walkCol = embCol.walkCollider;
                }
                SaveableObject so = body.GetComponent<SaveableObject>();
                if (so == null) so = body.GetComponentInParent<SaveableObject>();
                if (so != null && so.anchor != null) anchorObjTr = so.anchor.transform;
                else
                {
                    var ancCtrl = body.GetComponentInChildren<RopeControllerAnchor>(true);
                    if (ancCtrl != null && ancCtrl.joint != null) anchorObjTr = ancCtrl.joint.transform;
                }
            }

            try
            {
                GoPointer[] pointers = UnityEngine.Object.FindObjectsOfType<GoPointer>();
                for (int i = 0; i < pointers.Length; i++)
                {
                    GoPointer pointer = pointers[i];
                    if (pointer == null) continue;
                    PickupableItem held = pointer.GetHeldItem();
                    if (held == null) continue;
                    bool underBody = IsUnderTransform(held.transform, body);
                    bool underWalkCol = IsUnderTransform(held.transform, walkCol);
                    if (!underBody && !underWalkCol && held is ShipItem heldShip)
                    {
                        underBody = IsUnderTransform(heldShip.currentActualBoat, body);
                        underWalkCol = IsUnderTransform(heldShip.currentWalkCol, walkCol);
                    }
                    bool underAnchor = anchorObjTr != null && IsUnderTransform(held.transform, anchorObjTr);
                    bool belongsToBoatMooring = false;
                    if (!underBody && !underWalkCol && !underAnchor && body != null)
                    {
                        PickupableBoatMooringRope heldRope = held as PickupableBoatMooringRope;
                        if (heldRope == null && held is MooringRopeLengthAdjuster heldAdjuster)
                            heldRope = heldAdjuster.mooringRope;
                        if (heldRope != null)
                        {
                            BoatMooringRopes bm = body.GetComponent<BoatMooringRopes>();
                            if (bm == null) bm = body.GetComponentInChildren<BoatMooringRopes>(true);
                            if (bm != null && bm.ropes != null)
                            {
                                for (int r = 0; r < bm.ropes.Length; r++)
                                {
                                    if (bm.ropes[r] == heldRope) { belongsToBoatMooring = true; break; }
                                }
                            }
                        }
                    }
                    if (ForcedHandDropPolicy.ShouldDropVesselHeldItem(
                        forceAll: false,
                        underBody: underBody,
                        underWalkCol: underWalkCol,
                        underAnchor: underAnchor,
                        belongsToBoatMooring: belongsToBoatMooring))
                    {
                        ForcedHandDrop.DropPointerItem(pointer, held, notifyNetwork);
                    }
                }
            }
            catch { }
        }

        public static void EvacuateAndDisembarkVessel(
            ushort boatIndex,
            Transform body,
            Transform walkCol,
            bool forceDisembarkAll = false,
            Vector3? placeLocalPos = null,
            Quaternion? placeRot = null,
            bool notifyNetwork = true)
            => EvacuateVesselCore(boatIndex, body, walkCol, forceDisembarkAll, placeLocalPos, placeRot, notifyNetwork, dropHeld: true);

        internal static void ProjectNativeRescueShore(Vector3 placeLocalPos, Quaternion placeRot)
        {
            DropHeldItemsForVessel(null, null, forceAll: true, notifyNetwork: true);
            EvacuateVesselCore(0, null, null, true, placeLocalPos, placeRot, notifyNetwork: true, dropHeld: false);
        }

        private static void EvacuateVesselCore(ushort boatIndex, Transform body, Transform walkCol,
            bool forceDisembarkAll, Vector3? placeLocalPos, Quaternion? placeRot, bool notifyNetwork, bool dropHeld)
        {
            EnsureReflection();
            if (walkCol == null && body != null)
            {
                var embCol = body.GetComponentInChildren<BoatEmbarkCollider>(true);
                if (embCol != null) walkCol = embCol.walkCollider;
            }
            if (boatIndex != 0)
                ShipyardSync.ReleaseControls(boatIndex);

            if (dropHeld) DropHeldItemsForVessel(body, walkCol, forceDisembarkAll, notifyNetwork);

            Transform worldParent = Refs.shiftingWorld;
            bool resetAudioMixers = false;
            if (body != null || walkCol != null)
            {
                WindSoundPatches.ReleaseWinchAudioUnder(body);
                WindSoundPatches.ReleaseWinchAudioUnder(walkCol);
                EvacuateItemsUnderTransform(body, worldParent);
                EvacuateItemsUnderTransform(walkCol, worldParent);
                if (GameState.inBed != null && (IsUnderTransform(GameState.inBed, body) || IsUnderTransform(GameState.inBed, walkCol)))
                {
                    GameState.inBed = null;
                    GameState.sleeping = false;
                    resetAudioMixers = true;
                }
                if (body != null)
                {
                    if (GameState.lastBoat == body || GameState.lastBoat == body.parent) GameState.lastBoat = null;
                    if (GameState.lastOwnedBoat == body || GameState.lastOwnedBoat == body.parent) GameState.lastOwnedBoat = null;
                }
            }
            else if (forceDisembarkAll && GameState.inBed != null)
            {
                GameState.inBed = null;
                GameState.sleeping = false;
                resetAudioMixers = true;
            }

            CharacterController cc = Refs.charController != null
                ? Refs.charController
                : (Refs.ovrController != null ? Refs.ovrController.GetComponent<CharacterController>() : null);
            Transform ccTr = cc != null ? cc.transform : (Refs.ovrController != null ? Refs.ovrController.transform : null);
            Transform obsTr = Refs.observerMirror != null ? Refs.observerMirror.transform : null;
            PlayerEmbarkerNew emb = null;
            try { emb = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>(); } catch { }

            bool controllerOnVessel = ccTr != null && (IsUnderTransform(ccTr, body) || IsUnderTransform(ccTr, walkCol));
            bool observerOnVessel = obsTr != null && (IsUnderTransform(obsTr, body) || IsUnderTransform(obsTr, walkCol));
            bool gameStateBoatOnVessel = GameState.currentBoat != null &&
                (IsUnderTransform(GameState.currentBoat, body) || IsUnderTransform(GameState.currentBoat, walkCol));
            bool localOnVessel = EmbarkStabilityPolicy.ShouldEvacuateLocalPlayerFromVessel(
                forceDisembarkAll, controllerOnVessel, observerOnVessel, gameStateBoatOnVessel);

            if (localOnVessel)
            {
                var sitCoop = Runtime.CoopBehaviour.Instance;
                if (sitCoop != null && sitCoop.Sit != null && sitCoop.Sit.Sitting)
                {
                    try { sitCoop.Sit.StandUp(restorePosition: false); } catch { }
                }
                bool wasEnabled = cc != null && cc.enabled;
                if (cc != null) cc.enabled = false;
                try
                {
                    if (emb != null)
                    {
                        try { _embPlayerDisembark?.Invoke(emb, null); } catch { }
                        try { _embCurrentBoat?.SetValue(emb, null); } catch { }
                        try { _embCurrentSmallCol?.SetValue(emb, null); } catch { }
                        try { _embEmbarked?.SetValue(emb, false); } catch { }
                        try { _embFrameDelay?.SetValue(emb, 6); } catch { }
                        emb.debugOutCurrentBoat = null;
                    }
                    PlayerEmbarkGuard.SyncAfterScriptedDisembark(emb);
                    GameState.currentBoat = null;
                    if (GameState.indoors)
                    {
                        GameState.indoors = false;
                        resetAudioMixers = true;
                    }
                    if (obsTr != null && obsTr.parent != worldParent)
                        obsTr.SetParent(worldParent, true);
                    if (ccTr != null && ccTr.parent != worldParent)
                        ccTr.SetParent(worldParent, true);

                    if (placeLocalPos.HasValue)
                    {
                        Vector3 p = placeLocalPos.Value;
                        Quaternion q = placeRot ?? (ccTr != null ? ccTr.rotation : Quaternion.identity);
                        if (obsTr != null) { obsTr.position = p; obsTr.rotation = q; }
                        if (ccTr != null) { ccTr.position = p; ccTr.rotation = q; }
                        if (emb != null) { emb.transform.position = p; emb.transform.rotation = q; }
                    }
                    else if (obsTr != null && ccTr != null)
                    {
                        ccTr.position = obsTr.position;
                        ccTr.rotation = obsTr.rotation;
                    }
                }
                finally
                {
                    if (cc != null && wasEnabled) cc.enabled = true;
                }
                Physics.SyncTransforms();
            }
            else
            {
                // The player is on another boat or ashore; only scrub stale PlayerEmbarkerNew
                // references pointing at the removed vessel without disembarking them.
                PlayerEmbarkGuard.OnVesselRemoved(emb, body, walkCol);
            }

            if (resetAudioMixers)
                WindSoundPatches.ResetAudioMixersIfIdle();
        }

        private static void EvacuateItemsUnderTransform(Transform root, Transform worldParent)
        {
            if (root == null) return;
            ShipItem[] items = root.GetComponentsInChildren<ShipItem>(true);
            for (int i = 0; i < items.Length; i++)
            {
                ShipItem item = items[i];
                if (item == null || item.GetCurrentInventorySlot() >= 0) continue;
                try { _shipItemExitBoat?.Invoke(item, null); } catch { }
                if (IsUnderTransform(item.transform, root))
                    item.transform.SetParent(worldParent, true);
            }
            ItemRigidbody[] irbs = root.GetComponentsInChildren<ItemRigidbody>(true);
            for (int i = 0; i < irbs.Length; i++)
            {
                ItemRigidbody irb = irbs[i];
                if (irb == null) continue;
                try { irb.ExitBoat(); } catch { }
                if (IsUnderTransform(irb.transform, root))
                    irb.transform.SetParent(worldParent, true);
            }
        }

        private static void DestroyCloneEntry(
            CloneEntry entry,
            SaveableObject[] currentObjects,
            CharacterController cc,
            HashSet<BoatHorizon> removedHorizons,
            bool notifyNetwork = true)
        {
            _ = cc;
            LeopardCompat.OnCloneRemoved(entry.SceneIndex);
            HouseDoorSync.Instance?.RemoveVessel((ushort)entry.SceneIndex, entry.VesselId);
            DirtSync.Instance?.RemoveVessel(entry.Body, entry.Registered?.Keys);
            EvacuateAndDisembarkVessel(
                (ushort)entry.SceneIndex,
                entry.Body != null ? entry.Body.transform : null,
                entry.WalkCol != null ? entry.WalkCol.transform : null,
                notifyNetwork: notifyNetwork);
            MooringSync.ReleaseIncomingMoorings(
                (ushort)entry.SceneIndex,
                entry.Body != null ? entry.Body.transform : null);

            if (entry.Body != null)
            {
                BoatMooringRopes bm = entry.Body.GetComponent<BoatMooringRopes>();
                if (bm != null && bm.ropes != null)
                {
                    for (int r = 0; r < bm.ropes.Length; r++)
                    {
                        PickupableBoatMooringRope rope = bm.ropes[r];
                        if (rope == null) continue;
                        try { if (rope.IsMoored()) rope.Unmoor(); } catch { }
                        if (!rope.transform.IsChildOf(entry.Body.transform))
                            UnityEngine.Object.Destroy(rope.gameObject);
                    }
                }
            }

            if (entry.Horizon != null)
                removedHorizons.Add(entry.Horizon);

            if (currentObjects != null)
            {
                foreach (var registration in entry.Registered)
                {
                    int idx = registration.Key;
                    if (idx >= BoatSlots.LegacyStart && idx < currentObjects.Length &&
                        ReferenceEquals(currentObjects[idx], registration.Value))
                        currentObjects[idx] = null;
                }
            }

            if (entry.AnchorObj != null)
            {
                entry.AnchorObj.SetActive(false);
                UnityEngine.Object.Destroy(entry.AnchorObj);
            }
            if (entry.WalkCol != null)
            {
                entry.WalkCol.SetActive(false);
                UnityEngine.Object.Destroy(entry.WalkCol);
            }
            if (entry.Body != null)
            {
                BoatColorsCompat.ReleaseClone(entry.Body);
                entry.Body.SetActive(false);
                BoatCloneMaterials.ReleaseBeforeDestroy(entry.Body);
                UnityEngine.Object.Destroy(entry.Body);
            }
        }

        // GPButtonTrapdoor.Awake() adds the door's own collider to the walk deck and moves only that one. The
        // clone's door adds its own, so a copied collider would block the doorway for good.
        private static int StripCopiedTrapdoorColliders(Transform template, Dictionary<Transform, Transform> walkMap)
        {
            if (template == null || _trapdoorWalkCol == null) return 0;
            int removed = 0;
            foreach (GPButtonTrapdoor door in template.GetComponentsInChildren<GPButtonTrapdoor>(true))
            {
                if (!(_trapdoorWalkCol.GetValue(door) is Transform source) || source == null ||
                    !walkMap.TryGetValue(source, out Transform copy) || copy == null) continue;
                UnityEngine.Object.DestroyImmediate(copy.gameObject);
                removed++;
            }
            return removed;
        }

        /// <summary>
        /// Removes copies of runtime-only objects that live under a template hull or walk deck:
        /// ItemRigidbody proxies of the template's items and the local player rig. Must run while
        /// the copy is still inside the inactive staging object so none of them ever Awakes.
        /// </summary>
        private static int StripRuntimeOnlyObjects(Transform root)
        {
            if (root == null) return 0;
            var doomed = new List<GameObject>();
            foreach (ItemRigidbody c in root.GetComponentsInChildren<ItemRigidbody>(true))
                if (c != null) doomed.Add(c.gameObject);
            foreach (PlayerControllerMirror c in root.GetComponentsInChildren<PlayerControllerMirror>(true))
                if (c != null) doomed.Add(c.gameObject);
            foreach (OVRPlayerController c in root.GetComponentsInChildren<OVRPlayerController>(true))
                if (c != null) doomed.Add(c.gameObject);
            foreach (CharacterController c in root.GetComponentsInChildren<CharacterController>(true))
                if (c != null) doomed.Add(c.gameObject);
            foreach (ShipyardSailColChecker c in root.GetComponentsInChildren<ShipyardSailColChecker>(true))
                if (c != null) doomed.Add(c.gameObject);
            // RopeEffect.Start() instantiates a sibling ClothRope at runtime; copies keep frozen
            // template bone poses and duplicate once cloned RopeEffects Start().
            foreach (ClothRope c in root.GetComponentsInChildren<ClothRope>(true))
                if (c != null) doomed.Add(c.gameObject);
            // GPButtonSteeringWheel.Awake() spawns a TouchRotateHandle child and adds GoPointerMovement.
            foreach (TouchRotateHandle c in root.GetComponentsInChildren<TouchRotateHandle>(true))
                if (c != null) doomed.Add(c.gameObject);
            foreach (Transform t in root.GetComponentsInChildren<Transform>(true))
                if (t != null && t != root && t.name == "CoopKnockedBody")
                    doomed.Add(t.gameObject);

            int removed = 0;
            for (int i = 0; i < doomed.Count; i++)
            {
                GameObject go = doomed[i];
                if (go == null || go.transform == root) continue;
                UnityEngine.Object.DestroyImmediate(go);
                removed++;
            }

            // GoPointerButton.Start() adds cakeslice.Outline at runtime; copied Outlines stay enabled
            // as unmanaged orphans and flash every interactive part whenever OutlineEffect activates.
            foreach (cakeslice.Outline c in root.GetComponentsInChildren<cakeslice.Outline>(true))
            {
                if (c != null)
                {
                    UnityEngine.Object.DestroyImmediate(c);
                    removed++;
                }
            }
            foreach (GPButtonSteeringWheel wheel in root.GetComponentsInChildren<GPButtonSteeringWheel>(true))
            {
                if (wheel == null) continue;
                foreach (GoPointerMovement gpm in wheel.GetComponents<GoPointerMovement>())
                {
                    if (gpm != null)
                    {
                        UnityEngine.Object.DestroyImmediate(gpm);
                        removed++;
                    }
                }
            }
            return removed;
        }

        private static bool IsUnderTransform(Transform child, Transform ancestor)
            => child != null && ancestor != null && (child == ancestor || child.IsChildOf(ancestor));

        public static void ClearAllClones()
        {
            ExpectedClones.Clear();
            ReportedConflicts.Clear();
            BoatLocator.Invalidate();
            if (_clones.Count == 0)
            {
                RestoreAllHiddenStoredVanillaVessels(returningToSolo: true);
                return;
            }

            EnsureReflection();
            SaveLoadManager slm = SaveLoadManager.instance;
            SaveableObject[] currentObjects = slm != null && _slmCurrentObjects != null
                ? _slmCurrentObjects.GetValue(slm) as SaveableObject[]
                : null;

            CharacterController cc = Refs.charController;
            var removedHorizons = new HashSet<BoatHorizon>();
            foreach (var kv in _clones)
            {
                CloneEntry entry = kv.Value;
                if (entry == null) continue;
                DestroyCloneEntry(entry, currentObjects, cc, removedHorizons, notifyNetwork: false);
            }

            _clones.Clear();
            RigRetryAfter.Clear();
            RopeMaterialIsolationPatches.Clear();
            _nextOverflowChildSlot = OverflowChildSlotStart;
            PruneHorizonSwitcher(removedHorizons);
            // A clone may have occupied the original bollards until its destruction.
            RestoreAllHiddenStoredVanillaVessels(returningToSolo: true);
            BoatLocator.ForceRescan();
            Plugin.Logger?.LogInfo("[BoatClone] Cleared all dynamic boat clones.");
        }

    }
}

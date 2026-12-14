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
        public static bool RemoveClone(int cloneSceneIndex)
        {
            if (!_clones.TryGetValue(cloneSceneIndex, out CloneEntry entry) || entry == null)
                return false;

            EnsureReflection();
            SaveLoadManager slm = SaveLoadManager.instance;
            SaveableObject[] currentObjects = slm != null && _slmCurrentObjects != null
                ? _slmCurrentObjects.GetValue(slm) as SaveableObject[]
                : null;
            var removedHorizons = new HashSet<BoatHorizon>();
            DestroyCloneEntry(entry, currentObjects, Refs.charController, removedHorizons);
            _clones.Remove(cloneSceneIndex);
            PruneHorizonSwitcher(removedHorizons);
            BoatLocator.ForceRescan();
            Plugin.Logger?.LogInfo("[BoatClone] Removed dynamic boat sceneIndex=" + cloneSceneIndex);
            return true;
        }

        public static void PruneClonesNotInManifests(ICollection<int> keepClonedSceneIndices)
        {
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
                    DestroyCloneEntry(entry, currentObjects, cc, removedHorizons);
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
                    if (vr != null && vr.BoatIndex >= FirstClonedSceneIndex && vr.PrefabIndex > 0)
                        keepIndices.Add(vr.BoatIndex);
                }
            }

            PruneClonesNotInManifests(keepIndices);
            if (vessels == null)
                return;

            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr == null || vr.BoatIndex < FirstClonedSceneIndex || vr.PrefabIndex <= 0)
                    continue;

                var manifest = new VesselManifestDto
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
                EnsureVesselFromManifest(manifest, forcePoseUpdate: true, forceAppearanceReconcile: true);
            }
        }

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
                    if (vr == null || vr.BoatIndex <= 0 || vr.BoatIndex >= FirstClonedSceneIndex)
                        continue;
                    vanillaMap[vr.BoatIndex] = vr;
                }
            }

            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;
            int limit = Math.Min(FirstClonedSceneIndex, objs.Length);
            for (int sceneIdx = 1; sceneIdx < limit; sceneIdx++)
            {
                SaveableObject so = objs[sceneIdx];
                if (so == null) continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb == null || pb.isHouse) continue;

                if (vanillaMap.TryGetValue(sceneIdx, out VesselRecord vr) && vr != null)
                {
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
                        hasDamage: true,
                        resetUnspecifiedToDefault: true,
                        hidePurchaseUi: true,
                        purchasable: pb,
                        forceRebuild: true);
                    ApplyVesselPoseAndAnchor(so, vr.RealPos, vr.Rot, resetAnchorTransform: !vr.AnchorSet);
                }
                else
                {
                    bool conflictWithActiveVessel = false;
                    if ((sceneIdx == 10 || sceneIdx == 40 || sceneIdx == 80 || sceneIdx == 90) &&
                        vessels != null && CoordSpace.Ready)
                    {
                        Vector3 vanillaReal = CoordSpace.LocalToReal(so.transform.position);
                        for (int vi = 0; vi < vessels.Count; vi++)
                        {
                            VesselRecord other = vessels[vi];
                            if (other == null || other.IsStored || other.BoatIndex == sceneIdx) continue;
                            float dx = other.RealPos.x - vanillaReal.x;
                            float dz = other.RealPos.z - vanillaReal.z;
                            if (dx * dx + dz * dz < 18f * 18f)
                            {
                                conflictWithActiveVessel = true;
                                break;
                            }
                        }
                    }

                    if (conflictWithActiveVessel)
                    {
                        HideStoredVanillaVessel((ushort)sceneIdx, so, pb, shipyard);
                    }
                    else
                    {
                        bool wasHidden = UnhideStoredVanillaVessel((ushort)sceneIdx, so);
                        if (so.extraSetting)
                            UnownAndResetVanillaVessel((ushort)sceneIdx, so, pb, shipyard);
                        else if (wasHidden)
                            ShipyardSync.SetPurchaseUiVisible(pb, true);
                    }
                }
            }
        }

        public static void ReconcileAllMooringsAndAnchorsInPlace(IList<VesselRecord> vessels)
        {
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading || vessels == null)
                return;
            EnsureReflection();
            if (MooringSync.Instance != null)
            {
                BoatLocator.ForceRescan();
                MooringSync.Instance.RefreshFleetNow();
                MooringSync.Instance.Tick(0f);
            }
            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr == null || vr.BoatIndex == 0)
                    continue;
                SaveableObject so = SaveLoadManager.instance.GetObject(vr.BoatIndex);
                if (so != null)
                    ReconcileVesselMooringsAndAnchorInPlace(vr.BoatIndex, so, vr, rescanMoorings: false);
            }
        }

        private static void ReconcileVesselMooringsAndAnchorInPlace(ushort boatIndex, SaveableObject so, VesselRecord vr, bool rescanMoorings = true)
        {
            if (so == null || vr == null) return;
            EnsureReflection();
            BoatMooringRopes ropes = so.GetComponent<BoatMooringRopes>();
            if (ropes == null) ropes = so.GetComponentInChildren<BoatMooringRopes>(true);

            if (vr.Moorings == null || vr.Moorings.Count == 0)
            {
                MooringSync.Instance?.UnmoorAll(boatIndex, so.transform);
                if (ropes != null)
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        try { ropes.UnmoorAllRopes(); } catch { }
                    }
                }
            }
            else if (MooringSync.Instance != null)
            {
                if (rescanMoorings)
                {
                    BoatLocator.ForceRescan();
                    MooringSync.Instance.RefreshFleetNow();
                    MooringSync.Instance.Tick(0f);
                }
                MooringSync.Instance.ApplyHandoverMoorings(boatIndex, vr.Moorings.ToArray());
            }

            RopeControllerAnchor anchorCtrl = ropes != null ? ropes.GetAnchorController() : null;
            if (anchorCtrl == null) anchorCtrl = so.GetComponentInChildren<RopeControllerAnchor>(true);
            Anchor anc = anchorCtrl != null && anchorCtrl.joint != null ? anchorCtrl.joint.GetComponent<Anchor>() : null;
            if (anc == null && so.anchor != null) anc = so.anchor.GetComponent<Anchor>();
            if (anc == null) anc = so.GetComponentInChildren<Anchor>(true);
            AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anc, anchorCtrl, vr.AnchorSet, vr.AnchorLength);
        }

        internal static void UnownAndResetVanillaVessel(ushort boatIndex, SaveableObject so, PurchasableBoat pb, ShipyardSync shipyard)
        {
            if (so == null) return;
            EnsureReflection();
            EvacuateAndDisembarkVessel(boatIndex, so.transform, null);
            MooringSync.Instance?.UnmoorAll(boatIndex, so.transform);
            BoatMooringRopes ropes = so.GetComponent<BoatMooringRopes>();
            if (ropes == null) ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            if (ropes != null)
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    try { ropes.UnmoorAllRopes(); } catch { }
                }
            }
            RopeControllerAnchor anchorCtrl = ropes != null ? ropes.GetAnchorController() : null;
            if (anchorCtrl == null) anchorCtrl = so.GetComponentInChildren<RopeControllerAnchor>(true);
            Anchor anc = anchorCtrl != null && anchorCtrl.joint != null ? anchorCtrl.joint.GetComponent<Anchor>() : null;
            if (anc == null && so.anchor != null) anc = so.anchor.GetComponent<Anchor>();
            if (anc == null) anc = so.GetComponentInChildren<Anchor>(true);
            if (anchorCtrl != null)
            {
                anchorCtrl.currentLength = 0f;
                anchorCtrl.changed = true;
                if (AnchorSync.IsAnchorStartComplete(anchorCtrl))
                {
                    try { anchorCtrl.ResetAnchor(); } catch { }
                }
            }
            if (anc != null)
                AnchorSync.ApplyHandoverAnchorState(anc, false);
            if (shipyard != null)
                shipyard.UnownSceneVessel(so, pb);
            else
                so.extraSetting = false;
            BoatGenerationBook.Session.Set(boatIndex, 0u);
        }

        internal static void DropHeldItemsForVessel(Transform body, Transform walkCol = null, bool forceAll = false)
        {
            Transform anchorObjTr = null;
            if (body != null)
            {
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
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    GoPointer[] pointers = UnityEngine.Object.FindObjectsOfType<GoPointer>();
                    for (int i = 0; i < pointers.Length; i++)
                    {
                        GoPointer pointer = pointers[i];
                        if (pointer == null) continue;
                        PickupableItem held = pointer.GetHeldItem();
                        if (held == null) continue;
                        bool dropHeld = forceAll ||
                                        IsUnderTransform(held.transform, body) ||
                                        IsUnderTransform(held.transform, walkCol) ||
                                        (anchorObjTr != null && IsUnderTransform(held.transform, anchorObjTr));
                        if (!dropHeld && body != null && held is PickupableBoatMooringRope heldRope)
                        {
                            BoatMooringRopes bm = body.GetComponent<BoatMooringRopes>();
                            if (bm == null) bm = body.GetComponentInChildren<BoatMooringRopes>(true);
                            if (bm != null && bm.ropes != null)
                            {
                                for (int r = 0; r < bm.ropes.Length; r++)
                                {
                                    if (bm.ropes[r] == heldRope) { dropHeld = true; break; }
                                }
                            }
                        }
                        if (dropHeld)
                        {
                            try { held.OnDrop(); pointer.DropItem(); } catch { }
                        }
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
            Quaternion? placeRot = null)
        {
            EnsureReflection();
            if (walkCol == null && body != null)
            {
                var embCol = body.GetComponentInChildren<BoatEmbarkCollider>(true);
                if (embCol != null) walkCol = embCol.walkCollider;
            }
            if (boatIndex != 0)
                ShipyardSync.ReleaseControls(boatIndex);

            DropHeldItemsForVessel(body, walkCol, forceDisembarkAll);

            Transform worldParent = Refs.shiftingWorld;
            if (body != null || walkCol != null)
            {
                EvacuateItemsUnderTransform(body, worldParent);
                EvacuateItemsUnderTransform(walkCol, worldParent);
                if (GameState.inBed != null && (IsUnderTransform(GameState.inBed, body) || IsUnderTransform(GameState.inBed, walkCol)))
                {
                    GameState.inBed = null;
                    GameState.sleeping = false;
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
            }

            CharacterController cc = Refs.charController != null
                ? Refs.charController
                : (Refs.ovrController != null ? Refs.ovrController.GetComponent<CharacterController>() : null);
            Transform ccTr = cc != null ? cc.transform : (Refs.ovrController != null ? Refs.ovrController.transform : null);
            Transform obsTr = Refs.observerMirror != null ? Refs.observerMirror.transform : null;
            PlayerEmbarkerNew emb = null;
            try { emb = UnityEngine.Object.FindObjectOfType<PlayerEmbarkerNew>(); } catch { }

            bool localOnVessel = forceDisembarkAll ||
                (ccTr != null && (IsUnderTransform(ccTr, body) || IsUnderTransform(ccTr, walkCol))) ||
                (obsTr != null && (IsUnderTransform(obsTr, body) || IsUnderTransform(obsTr, walkCol))) ||
                (GameState.currentBoat != null && (IsUnderTransform(GameState.currentBoat, body) || IsUnderTransform(GameState.currentBoat, walkCol))) ||
                (emb != null && emb.debugOutCurrentBoat != null && (IsUnderTransform(emb.debugOutCurrentBoat, body) || IsUnderTransform(emb.debugOutCurrentBoat, walkCol)));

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
                    GameState.currentBoat = null;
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
            HashSet<BoatHorizon> removedHorizons)
        {
            _ = cc;
            EvacuateAndDisembarkVessel(
                (ushort)entry.SceneIndex,
                entry.Body != null ? entry.Body.transform : null,
                entry.WalkCol != null ? entry.WalkCol.transform : null);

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
                for (int i = 0; i < entry.RegisteredIndices.Count; i++)
                {
                    int idx = entry.RegisteredIndices[i];
                    if (idx >= FirstClonedSceneIndex && idx < currentObjects.Length)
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
                entry.Body.SetActive(false);
                UnityEngine.Object.Destroy(entry.Body);
            }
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
            RestoreAllHiddenStoredVanillaVessels();
            if (_clones.Count == 0)
                return;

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
                DestroyCloneEntry(entry, currentObjects, cc, removedHorizons);
            }

            _clones.Clear();
            _nextOverflowChildSlot = OverflowChildSlotStart;
            PruneHorizonSwitcher(removedHorizons);
            BoatLocator.ForceRescan();
            Plugin.Logger?.LogInfo("[BoatClone] Cleared all dynamic boat clones.");
        }

    }
}

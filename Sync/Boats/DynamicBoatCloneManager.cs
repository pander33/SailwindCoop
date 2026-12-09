using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Dynamically instantiates isolated hull clones at scene indices &gt;= 1000 (stride 10)
    /// from vanilla scene starter boat templates (e.g., #10 Dhow, #40 Cog, #80 Kakham).
    /// Handles walkCol cloning, mast/sail initialization, mooring rope initial-pose
    /// recovery, detached Anchor joint wiring, SaveLoadManager array expansion, and
    /// clean teardown on disconnect.
    /// </summary>
    internal static class DynamicBoatCloneManager
    {
        public const int FirstClonedSceneIndex = WorldDatabase.FirstClonedBoatIndex;
        public const int ClonedSceneStride = WorldDatabase.ClonedBoatIndexStride;
        private const int AnchorSlotOffset = 9;

        private sealed class CloneEntry
        {
            public int SceneIndex;
            public int PrefabIndex;
            public uint AppliedGeneration;
            public GameObject Body;
            public GameObject WalkCol;
            public GameObject AnchorObj;
            public BoatHorizon Horizon;
            public readonly List<int> RegisteredIndices = new List<int>();
        }

        private static readonly Dictionary<int, CloneEntry> _clones = new Dictionary<int, CloneEntry>();

        private static FieldInfo _slmCurrentObjects;
        private static FieldInfo _saveableLoaded;
        private static FieldInfo _saveableRegistered;
        private static FieldInfo _ropeInitialPos;
        private static FieldInfo _ropeInitialRot;
        private static FieldInfo _ropeInitialParent;
        private static FieldInfo _ropeBoatRb;
        private static FieldInfo _ropeLengthAdjuster;
        private static FieldInfo _ropeSpring;
        private static FieldInfo _anchorSet;
        private static FieldInfo _anchorControllerRopeEffect;
        private static FieldInfo _localItemsCachedItems;
        private static FieldInfo _localItemsLoaded;
        private static FieldInfo _localItemsBoatIndex;
        private static FieldInfo _purchaseBoatUi;
        private static MethodInfo _mastDetachAllRopes;
        private static bool _reflectionInit;

        public static bool IsClonedSceneIndex(int sceneIndex) => sceneIndex >= FirstClonedSceneIndex;

        public static int GetRegisteredCount() => _clones.Count;

        public static bool EnsureClone(int cloneSceneIndex, int templatePrefabIndex, bool suppressDefaultSails = false)
        {
            if (cloneSceneIndex < FirstClonedSceneIndex || templatePrefabIndex <= 0)
                return false;
            if (SaveLoadManager.instance == null)
                return false;

            if (_clones.TryGetValue(cloneSceneIndex, out CloneEntry existing))
            {
                if (existing.Body != null)
                    return true;
                _clones.Remove(cloneSceneIndex);
            }

            EnsureReflection();
            EnsureRegistryCapacity(cloneSceneIndex + ClonedSceneStride + 4);

            SaveableObject existingObj = SaveLoadManager.instance.GetObject(cloneSceneIndex);
            if (existingObj != null)
                return true;

            SaveableObject templateSaveable = FindTemplateSaveable(templatePrefabIndex);
            if (templateSaveable == null)
            {
                Plugin.Logger?.LogWarning("[BoatClone] Template hull sceneIndex=" + templatePrefabIndex + " is missing from SaveLoadManager.");
                return false;
            }

            return CloneTemplateCore(cloneSceneIndex, templatePrefabIndex, templateSaveable, suppressDefaultSails);
        }

        public static bool EnsureVesselFromManifest(VesselManifestDto manifest, bool forcePoseUpdate = false)
        {
            if (manifest == null || manifest.BoatIndex < FirstClonedSceneIndex || manifest.PrefabIndex <= 0)
                return false;

            bool existed = _clones.TryGetValue(manifest.BoatIndex, out CloneEntry entry) && entry != null && entry.Body != null;
            if (!existed && !EnsureClone(manifest.BoatIndex, manifest.PrefabIndex, suppressDefaultSails: manifest.HasCustomRig))
                return false;
            _clones.TryGetValue(manifest.BoatIndex, out entry);

            SaveLoadManager slm = SaveLoadManager.instance;
            SaveableObject clonedSaveable = slm != null ? slm.GetObject(manifest.BoatIndex) : null;
            if (clonedSaveable == null)
                return false;

            if (!existed || entry == null || entry.AppliedGeneration != manifest.Generation)
            {
                clonedSaveable.extraSetting = true;
                clonedSaveable.extraValue = manifest.Damage != null ? manifest.Damage.WaterLevel : 0f;
                clonedSaveable.extraValue1 = manifest.Damage != null ? manifest.Damage.HullDamage : 0f;
                clonedSaveable.extraValue2 = manifest.Damage != null ? manifest.Damage.Oakum : 0f;

                BoatDamage damage = clonedSaveable.GetComponent<BoatDamage>();
                if (damage != null && manifest.Damage != null)
                {
                    damage.waterLevel = manifest.Damage.WaterLevel;
                    damage.hullDamage = manifest.Damage.HullDamage;
                    damage.oakum = manifest.Damage.Oakum;
                }

                BoatCustomParts parts = clonedSaveable.GetComponent<BoatCustomParts>();
                if (parts != null && manifest.PartLayout != null && manifest.PartLayout.Length > 0)
                {
                    int count = Math.Min(manifest.PartLayout.Length, parts.availableParts.Count);
                    for (int i = 0; i < count; i++)
                    {
                        if (parts.availableParts[i] != null)
                            parts.availableParts[i].activeOption = manifest.PartLayout[i];
                    }
                    parts.RefreshParts();
                }
                BoatCustomColors colors = clonedSaveable.GetComponent<BoatCustomColors>();
                if (colors != null && manifest.HullColors != null && manifest.HullColors.Length > 0)
                {
                    colors.LoadColors((int[])manifest.HullColors.Clone());
                }
                if (manifest.HasCustomRig && (!existed || (entry != null && entry.AppliedGeneration != manifest.Generation)))
                {
                    ApplyManifestSailsAndModRig(clonedSaveable, manifest);
                }
                if (entry != null)
                    entry.AppliedGeneration = manifest.Generation;
            }

            if ((!existed || forcePoseUpdate) && CoordSpace.Ready)
            {
                Vector3 localPos = CoordSpace.RealToLocal(manifest.RealPos);
                Rigidbody rb = clonedSaveable.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    rb.position = localPos;
                    rb.rotation = manifest.Rot;
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
                clonedSaveable.transform.SetPositionAndRotation(localPos, manifest.Rot);

                if (clonedSaveable.anchor != null)
                {
                    ConfigurableJoint anchorJoint = clonedSaveable.anchor.GetComponent<ConfigurableJoint>();
                    Vector3 anchorOffset = anchorJoint != null ? anchorJoint.connectedAnchor : new Vector3(0f, 0.5f, 1.5f);
                    clonedSaveable.anchor.transform.SetPositionAndRotation(
                        clonedSaveable.transform.TransformPoint(anchorOffset),
                        manifest.Rot);
                }
            }

            if (!existed)
                BoatLocator.ForceRescan();
            return true;
        }

        public static void MarkBootstrapApplied(int cloneSceneIndex, uint generation)
        {
            if (_clones.TryGetValue(cloneSceneIndex, out CloneEntry entry) && entry != null)
                entry.AppliedGeneration = generation;
        }

        private static void ApplyManifestSailsAndModRig(SaveableObject clonedSaveable, VesselManifestDto manifest)
        {
            if (clonedSaveable == null || manifest == null) return;
            BoatRefs refs = clonedSaveable.GetComponent<BoatRefs>();
            if (refs != null && refs.masts != null)
            {
                for (int m = 0; m < refs.masts.Length; m++)
                {
                    Mast mast = refs.masts[m];
                    if (mast != null)
                    {
                        mast.RemoveAllSails();
                        if (_mastDetachAllRopes != null)
                        {
                            try { _mastDetachAllRopes.Invoke(mast, null); } catch { }
                        }
                    }
                }
                if (manifest.Sails != null && PrefabsDirectory.instance != null && PrefabsDirectory.instance.sails != null)
                {
                    for (int s = 0; s < manifest.Sails.Length; s++)
                    {
                        NetSailConfiguration sc = manifest.Sails[s];
                        if (sc == null || sc.Mast < 0 || sc.Mast >= refs.masts.Length || refs.masts[sc.Mast] == null)
                            continue;
                        if (sc.Prefab < 0 || sc.Prefab >= PrefabsDirectory.instance.sails.Length ||
                            PrefabsDirectory.instance.sails[sc.Prefab] == null)
                            continue;
                        refs.masts[sc.Mast].LoadSail(new SaveSailData
                        {
                            prefabIndex = sc.Prefab,
                            mastIndex = sc.Mast,
                            installHeight = sc.Height,
                            minAngle = sc.MinAngle,
                            maxAngle = sc.MaxAngle,
                            health = sc.Health,
                            sailColor = sc.Color,
                            scaleY = sc.ScaleY,
                            scaleZ = sc.ScaleZ,
                        });
                    }
                }
            }
            SaveableBoatCustomization custom = clonedSaveable.GetComponent<SaveableBoatCustomization>();
            if (custom != null && !string.IsNullOrEmpty(manifest.ModRig))
                ShipyardExpansionRig.Apply(custom, manifest.ModRig);
        }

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
                EnsureVesselFromManifest(manifest, forcePoseUpdate: true);
            }
        }

        private static void DestroyCloneEntry(
            CloneEntry entry,
            SaveableObject[] currentObjects,
            CharacterController cc,
            HashSet<BoatHorizon> removedHorizons)
        {
            if (cc != null &&
                ((entry.Body != null && IsUnderTransform(cc.transform, entry.Body.transform)) ||
                 (entry.WalkCol != null && IsUnderTransform(cc.transform, entry.WalkCol.transform))))
            {
                cc.transform.SetParent(null, true);
            }
            if (GameState.currentBoat != null &&
                ((entry.Body != null && IsUnderTransform(GameState.currentBoat, entry.Body.transform)) ||
                 (entry.WalkCol != null && IsUnderTransform(GameState.currentBoat, entry.WalkCol.transform))))
            {
                GameState.currentBoat = null;
            }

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

        private static bool IsUnderTransform(Transform child, Transform ancestor)
            => child != null && ancestor != null && (child == ancestor || child.IsChildOf(ancestor));

        public static void ClearAllClones()
        {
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
            PruneHorizonSwitcher(removedHorizons);
            BoatLocator.ForceRescan();
            Plugin.Logger?.LogInfo("[BoatClone] Cleared all dynamic boat clones.");
        }

        private static bool CloneTemplateCore(
            int cloneSceneIndex,
            int templatePrefabIndex,
            SaveableObject templateSaveable,
            bool suppressDefaultSails)
        {
            GameObject templateBody = templateSaveable.gameObject;
            Transform shiftingWorld = templateBody.transform.parent;

            BoatMooringRopes templateMoorings = templateBody.GetComponent<BoatMooringRopes>();
            PickupableBoatMooringRope[] templateRopes = templateMoorings != null ? templateMoorings.ropes : null;
            Anchor templateAnchor = templateSaveable.anchor;
            if (templateAnchor == null && templateMoorings != null)
                templateAnchor = templateMoorings.anchor;

            GameObject staging = new GameObject("CoopBoatCloneStaging_" + cloneSceneIndex);
            staging.SetActive(false);

            GameObject clonedWalkColObj = null;
            GameObject clonedBody = null;
            GameObject clonedAnchorObj = null;
            GameObject anchorDummyParent = null;

            try
            {
                // 1. Instantiate template body inside inactive staging so Awake() does not run prematurely.
                clonedBody = UnityEngine.Object.Instantiate(templateBody, staging.transform);
                clonedBody.name = templateBody.name + "_CoopClone_" + cloneSceneIndex;

                // Strip any loose cargo/item SaveablePrefabs copied from the template hull.
                SaveablePrefab[] copiedItems = clonedBody.GetComponentsInChildren<SaveablePrefab>(true);
                if (copiedItems != null)
                {
                    for (int i = 0; i < copiedItems.Length; i++)
                    {
                        if (copiedItems[i] != null)
                            UnityEngine.Object.DestroyImmediate(copiedItems[i].gameObject);
                    }
                }

                SaveableObject clonedSaveable = clonedBody.GetComponent<SaveableObject>();
                if (clonedSaveable == null)
                    throw new InvalidOperationException("Template hull missing SaveableObject.");

                clonedSaveable.sceneIndex = cloneSceneIndex;
                clonedSaveable.extraSetting = false;
                ResetSaveableFlags(clonedSaveable);

                // 2. Clone walkCol and remap BoatRefs / BoatEmbarkCollider / BoatPartOption / Mast links.
                BoatRefs clonedRefs = clonedBody.GetComponent<BoatRefs>();
                Transform walkColParent = null;
                Transform clonedWalkCol = null;
                if (clonedRefs != null && clonedRefs.walkCol != null)
                {
                    Transform templateWalkCol = clonedRefs.walkCol;
                    walkColParent = templateWalkCol.parent;

                    int slotOrdinal = ((cloneSceneIndex - FirstClonedSceneIndex) / ClonedSceneStride) + 1;
                    Vector3 walkOffset = new Vector3(slotOrdinal * 150f, slotOrdinal * -500f, slotOrdinal * 150f);

                    clonedWalkColObj = UnityEngine.Object.Instantiate(templateWalkCol.gameObject, staging.transform);
                    clonedWalkColObj.name = templateWalkCol.name + "_CoopClone_" + cloneSceneIndex;
                    clonedWalkColObj.transform.SetPositionAndRotation(
                        templateWalkCol.position + walkOffset,
                        templateWalkCol.rotation);
                    clonedWalkCol = clonedWalkColObj.transform;

                    var walkMap = new Dictionary<Transform, Transform>();
                    MapHierarchyRecursive(templateWalkCol, clonedWalkCol, walkMap);
                    clonedRefs.walkCol = clonedWalkCol;

                    BoatEmbarkCollider[] embarkCols = clonedBody.GetComponentsInChildren<BoatEmbarkCollider>(true);
                    if (embarkCols != null)
                    {
                        for (int i = 0; i < embarkCols.Length; i++)
                        {
                            BoatEmbarkCollider ec = embarkCols[i];
                            if (ec != null && ec.walkCollider != null && walkMap.TryGetValue(ec.walkCollider, out Transform mapped))
                                ec.walkCollider = mapped;
                        }
                    }

                    BoatPartOption[] partOpts = clonedBody.GetComponentsInChildren<BoatPartOption>(true);
                    if (partOpts != null)
                    {
                        for (int i = 0; i < partOpts.Length; i++)
                        {
                            BoatPartOption po = partOpts[i];
                            if (po != null && po.walkColObject != null &&
                                walkMap.TryGetValue(po.walkColObject.transform, out Transform mappedWalkObj))
                            {
                                po.walkColObject = mappedWalkObj.gameObject;
                            }
                        }
                    }

                    Mast[] clonedMasts = clonedBody.GetComponentsInChildren<Mast>(true);
                    Rigidbody clonedRb = clonedBody.GetComponent<Rigidbody>();
                    if (clonedMasts != null)
                    {
                        for (int i = 0; i < clonedMasts.Length; i++)
                        {
                            Mast m = clonedMasts[i];
                            if (m == null) continue;
                            m.shipRigidbody = clonedRb;
                            if (m.walkColMast != null && walkMap.TryGetValue(m.walkColMast, out Transform mappedMast))
                                m.walkColMast = mappedMast;
                            DestroyCopiedSails(m, clonedBody.transform);
                            if (suppressDefaultSails)
                            {
                                m.startSailPrefab = null;
                                m.startSailPrefabs = Array.Empty<GameObject>();
                            }
                        }
                    }

                    // Clear pre-copied template Mast references so BoatRefs.RegisterMast populates fresh array on Awake.
                    clonedRefs.masts = Array.Empty<Mast>();
                }
                else
                {
                    Mast[] clonedMasts = clonedBody.GetComponentsInChildren<Mast>(true);
                    if (clonedMasts != null)
                    {
                        for (int i = 0; i < clonedMasts.Length; i++)
                        {
                            Mast m = clonedMasts[i];
                            if (m == null) continue;
                            DestroyCopiedSails(m, clonedBody.transform);
                            if (suppressDefaultSails)
                            {
                                m.startSailPrefab = null;
                                m.startSailPrefabs = Array.Empty<GameObject>();
                            }
                        }
                    }
                    if (clonedRefs != null)
                        clonedRefs.masts = Array.Empty<Mast>();
                }

                // 3. Reset MooringSet & PickupableBoatMooringRopes cleanly to coil poses (template might be moored!).
                var bodyTransformMap = new Dictionary<Transform, Transform>();
                MapHierarchyRecursive(templateBody.transform, clonedBody.transform, bodyTransformMap);
                var ropeRemap = new Dictionary<PickupableBoatMooringRope, PickupableBoatMooringRope>();
                Rigidbody clonedBodyRbForRopes = clonedBody.GetComponent<Rigidbody>();

                BoatMooringRopes clonedMoorings = clonedBody.GetComponent<BoatMooringRopes>();
                var registeredIndices = new List<int> { cloneSceneIndex };
                if (clonedMoorings != null)
                {
                    clonedMoorings.mooringFront = null;
                    clonedMoorings.mooringBack = null;

                    if (clonedMoorings.mooringSet != null && clonedMoorings.mooringSet.ropes != null)
                    {
                        int ropeCount = clonedMoorings.mooringSet.ropes.Length;
                        clonedMoorings.ropes = new PickupableBoatMooringRope[ropeCount];
                        for (int i = 0; i < ropeCount; i++)
                        {
                            SaveableObject ropeSo = clonedMoorings.mooringSet.ropes[i];
                            if (ropeSo == null) continue;

                            PickupableBoatMooringRope srcTemplateRope = (templateRopes != null && i < templateRopes.Length) ? templateRopes[i] : null;
                            if (!ropeSo.transform.IsChildOf(clonedBody.transform))
                            {
                                Transform targetParent = clonedMoorings.mooringSet.transform;
                                if (srcTemplateRope != null && _ropeInitialParent != null)
                                {
                                    var origParent = _ropeInitialParent.GetValue(srcTemplateRope) as Transform;
                                    if (origParent != null && bodyTransformMap.TryGetValue(origParent, out Transform mappedParent))
                                        targetParent = mappedParent;
                                }
                                GameObject dupRopeObj = UnityEngine.Object.Instantiate(ropeSo.gameObject, targetParent);
                                dupRopeObj.name = ropeSo.name + "_CoopClone_" + cloneSceneIndex;
                                SpringJoint dupSpring = dupRopeObj.GetComponent<SpringJoint>();
                                if (dupSpring != null) UnityEngine.Object.DestroyImmediate(dupSpring);
                                Rigidbody dupRb = dupRopeObj.GetComponent<Rigidbody>();
                                if (dupRb != null)
                                {
                                    dupRb.velocity = Vector3.zero;
                                    dupRb.angularVelocity = Vector3.zero;
                                    dupRb.isKinematic = true;
                                }
                                ropeSo = dupRopeObj.GetComponent<SaveableObject>();
                                clonedMoorings.mooringSet.ropes[i] = ropeSo;
                            }

                            int expectedIdx = cloneSceneIndex + i + 1;
                            ropeSo.sceneIndex = expectedIdx;
                            ropeSo.extraSetting = false;
                            ResetSaveableFlags(ropeSo);
                            registeredIndices.Add(expectedIdx);

                            PickupableBoatMooringRope clonedRope = ropeSo.GetComponent<PickupableBoatMooringRope>();
                            clonedMoorings.ropes[i] = clonedRope;
                            if (clonedRope != null)
                            {
                                clonedRope.held = null;
                                if (clonedRope.gameObject.layer == 2) clonedRope.gameObject.layer = 0;
                                Collider ropeCol = clonedRope.GetComponent<Collider>();
                                if (ropeCol != null) ropeCol.enabled = true;
                                if (srcTemplateRope != null)
                                    ropeRemap[srcTemplateRope] = clonedRope;
                                if (_ropeSpring != null) _ropeSpring.SetValue(clonedRope, null);
                                if (_ropeInitialParent != null) _ropeInitialParent.SetValue(clonedRope, clonedRope.transform.parent);
                                if (_ropeBoatRb != null && clonedBodyRbForRopes != null) _ropeBoatRb.SetValue(clonedRope, clonedBodyRbForRopes);
                                if (srcTemplateRope != null)
                                {
                                    if (_ropeInitialPos != null)
                                    {
                                        object pos = _ropeInitialPos.GetValue(srcTemplateRope);
                                        if (pos is Vector3 v)
                                            clonedRope.transform.localPosition = v;
                                    }
                                    if (_ropeInitialRot != null)
                                    {
                                        object rot = _ropeInitialRot.GetValue(srcTemplateRope);
                                        if (rot is Quaternion q)
                                            clonedRope.transform.localRotation = q;
                                    }
                                }
                            }
                        }
                    }
                }

                MooringRopeLengthAdjuster[] copiedAdjusters = clonedBody.GetComponentsInChildren<MooringRopeLengthAdjuster>(true);
                if (copiedAdjusters != null)
                {
                    for (int a = 0; a < copiedAdjusters.Length; a++)
                    {
                        MooringRopeLengthAdjuster adj = copiedAdjusters[a];
                        if (adj == null) continue;
                        adj.held = null;
                        if (adj.gameObject.layer == 2) adj.gameObject.layer = 0;
                        if (adj.mooringRope == null) continue;
                        if (ropeRemap.TryGetValue(adj.mooringRope, out PickupableBoatMooringRope remappedRope))
                        {
                            adj.mooringRope = remappedRope;
                            if (_ropeLengthAdjuster != null)
                                _ropeLengthAdjuster.SetValue(remappedRope, adj);
                        }
                    }
                }
                PickupableItem[] copiedPickups = clonedBody.GetComponentsInChildren<PickupableItem>(true);
                if (copiedPickups != null)
                {
                    for (int p = 0; p < copiedPickups.Length; p++)
                    {
                        PickupableItem pi = copiedPickups[p];
                        if (pi == null) continue;
                        pi.held = null;
                        if (pi.gameObject.layer == 2) pi.gameObject.layer = 0;
                    }
                }

                // 3b. Ensure any remaining child SaveableObjects under clonedBody get distinct indices < cloneSceneIndex + 9.
                SaveableObject[] childSaveables = clonedBody.GetComponentsInChildren<SaveableObject>(true);
                int nextSubSlot = 1;
                if (childSaveables != null)
                {
                    for (int i = 0; i < childSaveables.Length; i++)
                    {
                        SaveableObject childSo = childSaveables[i];
                        if (childSo == null || childSo == clonedSaveable)
                            continue;
                        if (registeredIndices.Contains(childSo.sceneIndex))
                            continue;
                        while (nextSubSlot < AnchorSlotOffset && registeredIndices.Contains(cloneSceneIndex + nextSubSlot))
                            nextSubSlot++;
                        if (nextSubSlot < AnchorSlotOffset)
                        {
                            int assignedIdx = cloneSceneIndex + nextSubSlot;
                            childSo.sceneIndex = assignedIdx;
                            childSo.extraSetting = false;
                            ResetSaveableFlags(childSo);
                            registeredIndices.Add(assignedIdx);
                            nextSubSlot++;
                        }
                    }
                }

                // 4. Clone Anchor into dummy 2-level child under clonedBody so Anchor.Awake() reparents to shiftingWorld.
                Rigidbody clonedBodyRbForAnchor = clonedBody.GetComponent<Rigidbody>();
                if (templateAnchor != null && clonedBodyRbForAnchor != null)
                {
                    anchorDummyParent = new GameObject("CoopAnchorParent");
                    anchorDummyParent.transform.SetParent(clonedBody.transform, false);

                    clonedAnchorObj = UnityEngine.Object.Instantiate(templateAnchor.gameObject, anchorDummyParent.transform);
                    clonedAnchorObj.name = templateAnchor.name + "_CoopClone_" + cloneSceneIndex;

                    Anchor clonedAnchor = clonedAnchorObj.GetComponent<Anchor>();
                    ConfigurableJoint clonedJoint = clonedAnchorObj.GetComponent<ConfigurableJoint>();
                    if (clonedJoint != null)
                        clonedJoint.connectedBody = clonedBodyRbForAnchor;

                    if (clonedAnchor != null)
                    {
                        if (_anchorSet != null) _anchorSet.SetValue(clonedAnchor, false);
                        Vector3 bodyLocalAnchor = clonedJoint != null ? clonedJoint.connectedAnchor : new Vector3(0f, 0.5f, 1.5f);
                        clonedAnchorObj.transform.SetPositionAndRotation(
                            clonedBody.transform.TransformPoint(bodyLocalAnchor),
                            clonedBody.transform.rotation);
                        SaveableObject anchorSo = clonedAnchorObj.GetComponent<SaveableObject>();
                        if (anchorSo != null)
                        {
                            int anchorSceneIdx = cloneSceneIndex + AnchorSlotOffset;
                            anchorSo.sceneIndex = anchorSceneIdx;
                            anchorSo.extraSetting = false;
                            ResetSaveableFlags(anchorSo);
                            registeredIndices.Add(anchorSceneIdx);
                        }
                        clonedSaveable.anchor = clonedAnchor;
                        if (clonedMoorings != null)
                            clonedMoorings.anchor = clonedAnchor;

                        RopeControllerAnchor rca = clonedBody.GetComponentInChildren<RopeControllerAnchor>(true);
                        if (rca != null)
                        {
                            rca.joint = clonedJoint;
                            if (_anchorControllerRopeEffect != null)
                            {
                                var origRope = _anchorControllerRopeEffect.GetValue(rca) as RopeEffect;
                                if (origRope != null && origRope.transform.IsChildOf(templateAnchor.transform))
                                {
                                    var anchorMap = new Dictionary<Transform, Transform>();
                                    MapHierarchyRecursive(templateAnchor.transform, clonedAnchorObj.transform, anchorMap);
                                    if (anchorMap.TryGetValue(origRope.transform, out Transform mappedAnchorTransform))
                                    {
                                        RopeEffect mappedRe = mappedAnchorTransform.GetComponent<RopeEffect>();
                                        if (mappedRe != null)
                                            _anchorControllerRopeEffect.SetValue(rca, mappedRe);
                                    }
                                }
                            }
                        }
                    }

                    // Set activeSelf = true while clonedBody is still inside inactive staging so Awake fires cleanly upon activation.
                    clonedAnchorObj.SetActive(true);
                }

                // 5. Reset BoatLocalItems cleanly so SafeToEnableBoatPhysics() passes when in bubble.
                BoatLocalItems clonedLocalItems = clonedBody.GetComponent<BoatLocalItems>();
                if (clonedLocalItems != null)
                {
                    if (_localItemsCachedItems != null)
                        _localItemsCachedItems.SetValue(clonedLocalItems, new List<SavePrefabData>());
                    if (_localItemsLoaded != null)
                        _localItemsLoaded.SetValue(clonedLocalItems, false);
                    if (_localItemsBoatIndex != null)
                        _localItemsBoatIndex.SetValue(clonedLocalItems, cloneSceneIndex);
                }

                // 6. Reparent cleanly into world hierarchy and wake Awake() on walkCol -> Body (and child Anchor).
                if (clonedWalkCol != null)
                {
                    clonedWalkCol.SetParent(walkColParent, true);
                    clonedWalkColObj.SetActive(true);
                }

                clonedBody.SetActive(false);
                clonedBody.transform.SetParent(shiftingWorld, false);
                clonedBody.SetActive(true);

                if (clonedAnchorObj != null && clonedAnchorObj.transform.parent != shiftingWorld)
                    clonedAnchorObj.transform.SetParent(shiftingWorld, true);
                if (anchorDummyParent != null)
                    UnityEngine.Object.Destroy(anchorDummyParent);

                BoatHorizon clonedHorizon = clonedBody.GetComponentInChildren<BoatHorizon>(true);
                if (clonedHorizon != null)
                    RegisterHorizonInSwitcher(clonedHorizon);

                PurchasableBoat clonedPurchasable = clonedBody.GetComponent<PurchasableBoat>();
                if (clonedPurchasable != null)
                {
                    // Keep PurchasableBoat.price intact for shipyard refit multiplier math; hide FOR SALE UI only.
                    try
                    {
                        GameObject ui = _purchaseBoatUi?.GetValue(clonedPurchasable) as GameObject;
                        if (ui != null)
                            ui.SetActive(false);
                    }
                    catch { }
                    clonedSaveable.extraSetting = true;
                }

                var entry = new CloneEntry
                {
                    SceneIndex = cloneSceneIndex,
                    PrefabIndex = templatePrefabIndex,
                    AppliedGeneration = 0u,
                    Body = clonedBody,
                    WalkCol = clonedWalkColObj,
                    AnchorObj = clonedAnchorObj,
                    Horizon = clonedHorizon,
                };
                entry.RegisteredIndices.AddRange(registeredIndices);
                _clones[cloneSceneIndex] = entry;

                Plugin.Logger?.LogInfo("[BoatClone] Created dynamic boat sceneIndex=" + cloneSceneIndex +
                    " from template=" + templatePrefabIndex +
                    " registered=" + string.Join(",", registeredIndices));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogError("[BoatClone] Failed to clone template=" + templatePrefabIndex +
                    " into sceneIndex=" + cloneSceneIndex + ": " + ex);
                if (clonedAnchorObj != null) UnityEngine.Object.Destroy(clonedAnchorObj);
                if (clonedWalkColObj != null) UnityEngine.Object.Destroy(clonedWalkColObj);
                if (clonedBody != null) UnityEngine.Object.Destroy(clonedBody);
                return false;
            }
            finally
            {
                if (staging != null)
                    UnityEngine.Object.Destroy(staging);
            }
        }

        private static SaveableObject FindTemplateSaveable(int templatePrefabIndex)
        {
            SaveLoadManager slm = SaveLoadManager.instance;
            if (slm == null) return null;
            SaveableObject[] objs = slm.GetCurrentObjects();
            if (objs != null && templatePrefabIndex >= 0 && templatePrefabIndex < objs.Length && objs[templatePrefabIndex] != null)
                return objs[templatePrefabIndex];

            Transform hull = BoatLocator.FindByIndex((ushort)templatePrefabIndex);
            return hull != null ? hull.GetComponentInParent<SaveableObject>() : null;
        }

        private static void EnsureRegistryCapacity(int minLength)
        {
            SaveLoadManager slm = SaveLoadManager.instance;
            if (slm == null || _slmCurrentObjects == null) return;
            var current = _slmCurrentObjects.GetValue(slm) as SaveableObject[];
            if (current == null)
            {
                _slmCurrentObjects.SetValue(slm, new SaveableObject[minLength]);
                return;
            }
            if (current.Length >= minLength)
                return;

            var expanded = new SaveableObject[Math.Max(minLength, current.Length + 64)];
            Array.Copy(current, expanded, current.Length);
            _slmCurrentObjects.SetValue(slm, expanded);
        }

        private static void ResetSaveableFlags(SaveableObject so)
        {
            if (so == null) return;
            if (_saveableLoaded != null) _saveableLoaded.SetValue(so, false);
            if (_saveableRegistered != null) _saveableRegistered.SetValue(so, false);
        }

        private static void DestroyCopiedSails(Mast mast, Transform cloneRoot)
        {
            if (mast == null) return;
            if (mast.sails != null)
            {
                for (int i = 0; i < mast.sails.Count; i++)
                {
                    GameObject sail = mast.sails[i];
                    if (sail != null && sail.transform.IsChildOf(cloneRoot))
                        UnityEngine.Object.DestroyImmediate(sail);
                }
                mast.sails.Clear();
            }
            if (_mastDetachAllRopes != null)
            {
                try { _mastDetachAllRopes.Invoke(mast, null); } catch { }
            }
            SailConnections[] strayConnections = cloneRoot != null ? cloneRoot.GetComponentsInChildren<SailConnections>(true) : null;
            if (strayConnections != null)
            {
                for (int i = 0; i < strayConnections.Length; i++)
                {
                    if (strayConnections[i] != null)
                        UnityEngine.Object.DestroyImmediate(strayConnections[i].gameObject);
                }
            }
        }

        private static void MapHierarchyRecursive(Transform src, Transform dst, Dictionary<Transform, Transform> map)
        {
            if (src == null || dst == null) return;
            map[src] = dst;
            int count = Math.Min(src.childCount, dst.childCount);
            for (int i = 0; i < count; i++)
                MapHierarchyRecursive(src.GetChild(i), dst.GetChild(i), map);
        }

        private static void RegisterHorizonInSwitcher(BoatHorizon horizon)
        {
            if (horizon == null) return;
            BoatHorizonPerformanceSwitcher switcher = UnityEngine.Object.FindObjectOfType<BoatHorizonPerformanceSwitcher>();
            if (switcher == null) return;

            BoatHorizon[] prev = switcher.horizons;
            if (prev == null)
            {
                switcher.horizons = new[] { horizon };
                return;
            }
            for (int i = 0; i < prev.Length; i++)
            {
                if (prev[i] == horizon)
                    return;
            }
            var next = new BoatHorizon[prev.Length + 1];
            Array.Copy(prev, next, prev.Length);
            next[prev.Length] = horizon;
            switcher.horizons = next;
        }

        private static void PruneHorizonSwitcher(HashSet<BoatHorizon> removedHorizons)
        {
            BoatHorizonPerformanceSwitcher switcher = UnityEngine.Object.FindObjectOfType<BoatHorizonPerformanceSwitcher>();
            if (switcher == null || switcher.horizons == null) return;

            var kept = new List<BoatHorizon>(switcher.horizons.Length);
            for (int i = 0; i < switcher.horizons.Length; i++)
            {
                BoatHorizon bh = switcher.horizons[i];
                if (bh != null && !removedHorizons.Contains(bh))
                    kept.Add(bh);
            }
            switcher.horizons = kept.ToArray();
        }

        private static void EnsureReflection()
        {
            if (_reflectionInit) return;
            _reflectionInit = true;
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
            _slmCurrentObjects = typeof(SaveLoadManager).GetField("currentObjects", flags);
            _saveableLoaded = typeof(SaveableObject).GetField("loaded", flags);
            _saveableRegistered = typeof(SaveableObject).GetField("registered", flags);
            _ropeInitialPos = typeof(PickupableBoatMooringRope).GetField("initialPos", flags);
            _ropeInitialRot = typeof(PickupableBoatMooringRope).GetField("initialRot", flags);
            _ropeInitialParent = typeof(PickupableBoatMooringRope).GetField("initialParent", flags);
            _ropeBoatRb = typeof(PickupableBoatMooringRope).GetField("boatRigidbody", flags);
            _ropeLengthAdjuster = typeof(PickupableBoatMooringRope).GetField("lengthAdjuster", flags);
            _ropeSpring = typeof(PickupableBoatMooringRope).GetField("mooredToSpring", flags);
            _anchorSet = typeof(Anchor).GetField("set", flags);
            _anchorControllerRopeEffect = typeof(RopeControllerAnchor).GetField("anchorRope", flags);
            _localItemsCachedItems = typeof(BoatLocalItems).GetField("cachedItems", flags);
            _localItemsLoaded = typeof(BoatLocalItems).GetField("itemsLoaded", flags);
            _localItemsBoatIndex = typeof(BoatLocalItems).GetField("boatIndex", flags);
            _purchaseBoatUi = typeof(PurchasableBoat).GetField("purchaseUI", flags);
            _mastDetachAllRopes = typeof(Mast).GetMethod("DetachAllRopes", flags);
        }
    }
}

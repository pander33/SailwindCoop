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
    /// from vanilla scene starter boat templates (e.g., #10 Dhow, #40 Cog, #90 Kakham).
    /// Handles walkCol cloning, mast/sail initialization, mooring rope initial-pose
    /// recovery, detached Anchor joint wiring, SaveLoadManager array expansion, and
    /// clean teardown on disconnect.
    /// </summary>
    internal static class DynamicBoatCloneManager
    {
        public const int FirstClonedSceneIndex = WorldDatabase.FirstClonedBoatIndex;
        public const int ClonedSceneStride = WorldDatabase.ClonedBoatIndexStride;
        private const int AnchorSlotOffset = 9;
        private const int OverflowChildSlotStart = 70000;

        private sealed class CloneEntry
        {
            public int SceneIndex;
            public int PrefabIndex;
            public uint AppliedGeneration;
            public bool FromPristinePrototype;
            public GameObject Body;
            public GameObject WalkCol;
            public GameObject AnchorObj;
            public BoatHorizon Horizon;
            public readonly List<int> RegisteredIndices = new List<int>();
        }

        private sealed class StockRigSnapshot
        {
            public NetSailConfiguration[] Sails;
            public string ModRig;
            public int[] PartLayout;
            public int[] HullColors;
        }

        private sealed class HullPrototype
        {
            public int PrefabIndex;
            public GameObject Container;
            public GameObject Body;
            public GameObject WalkCol;
            public GameObject AnchorObj;
            public int BodyChildIndex;
            public int WalkColChildIndex = -1;
            public int AnchorChildIndex = -1;
            public Transform WalkColParent;
            public Vector3 WalkColBasePos;
            public Quaternion WalkColBaseRot;
            public float BaseMass;
            public float BaseBuoyancy;
            public bool ProbesAlreadyScaled;
        }

        private static readonly Dictionary<int, CloneEntry> _clones = new Dictionary<int, CloneEntry>();
        private static readonly Dictionary<int, StockRigSnapshot> _stockRigs = new Dictionary<int, StockRigSnapshot>();
        private static readonly Dictionary<int, HullPrototype> _prototypes = new Dictionary<int, HullPrototype>();
        private static readonly Dictionary<ushort, bool> _hiddenStoredVanillaBoats = new Dictionary<ushort, bool>();
        private static GameObject _prototypeRoot;
        private static bool _anySaveLoadedInScene;
        private static int _nextOverflowChildSlot = OverflowChildSlotStart;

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
        private static FieldInfo _localItemsFixedFrames;
        private static FieldInfo _localItemsBoatIndex;
        private static FieldInfo _boatMassSelfMass;
        private static FieldInfo _boatProbesCustomScale;
        private static FieldInfo _boatDamageBaseBuoyancy;
        private static FieldInfo _purchaseBoatUi;
        private static FieldInfo _embCurrentBoat;
        private static FieldInfo _embCurrentSmallCol;
        private static FieldInfo _embEmbarked;
        private static FieldInfo _embFrameDelay;
        private static MethodInfo _embPlayerDisembark;
        private static MethodInfo _shipItemExitBoat;
        private static MethodInfo _mastDetachAllRopes;
        private static bool _reflectionInit;
        private static SaveableObject[] _lastStockRigScannedObjects;
        private static int _lastStockRigScannedObjectCount;

        public static bool IsClonedSceneIndex(int sceneIndex) => sceneIndex >= FirstClonedSceneIndex;

        public static int GetRegisteredCount() => _clones.Count;

        public static int GetPrototypeCount() => _prototypes.Count;

        public static void ClearStockRigs()
        {
            _stockRigs.Clear();
            _prototypes.Clear();
            if (_prototypeRoot != null)
            {
                UnityEngine.Object.Destroy(_prototypeRoot);
                _prototypeRoot = null;
            }
            _anySaveLoadedInScene = false;
            _nextOverflowChildSlot = OverflowChildSlotStart;
            _lastStockRigScannedObjects = null;
            _lastStockRigScannedObjectCount = 0;
        }

        public static void OnBeforeLoadGame()
        {
            RestoreAllHiddenStoredVanillaVessels();
            CaptureAllVanillaStockRigsIfNeeded(forceImmediate: true);
            _anySaveLoadedInScene = true;
        }

        public static void RestoreAllHiddenStoredVanillaVessels()
        {
            if (_hiddenStoredVanillaBoats.Count == 0)
                return;
            SaveLoadManager slm = SaveLoadManager.instance;
            var hidden = new List<KeyValuePair<ushort, bool>>(_hiddenStoredVanillaBoats);
            _hiddenStoredVanillaBoats.Clear();
            if (slm != null)
            {
                for (int i = 0; i < hidden.Count; i++)
                {
                    var kv = hidden[i];
                    SaveableObject so = slm.GetObject(kv.Key);
                    if (so != null)
                    {
                        if (!so.gameObject.activeSelf)
                            so.gameObject.SetActive(true);
                        Rigidbody rb = so.GetComponent<Rigidbody>();
                        if (rb != null)
                            rb.isKinematic = kv.Value;
                        if (!so.extraSetting)
                            ShipyardSync.SetPurchaseUiVisible(so.GetComponent<PurchasableBoat>(), true);
                    }
                }
            }
        }

        private static bool UnhideStoredVanillaVessel(ushort boatIndex, SaveableObject so)
        {
            bool wasTracked = _hiddenStoredVanillaBoats.TryGetValue(boatIndex, out bool prevKinematic);
            if (wasTracked)
                _hiddenStoredVanillaBoats.Remove(boatIndex);
            bool changed = wasTracked;
            if (so != null)
            {
                if (!so.gameObject.activeSelf)
                {
                    so.gameObject.SetActive(true);
                    changed = true;
                }
                if (wasTracked)
                {
                    Rigidbody rb = so.GetComponent<Rigidbody>();
                    if (rb != null)
                        rb.isKinematic = prevKinematic;
                }
            }
            return changed;
        }

        internal static void HideConflictingUnownedVanillaStarterNear(Vector3 realPos, ushort excludeBoatIndex = 0)
        {
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready)
                return;
            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;
            int[] starterIndices = new[] { 10, 40, 90 };
            for (int si = 0; si < starterIndices.Length; si++)
            {
                int sceneIdx = starterIndices[si];
                if (sceneIdx == excludeBoatIndex)
                    continue;
                SaveableObject so = SaveLoadManager.instance.GetObject(sceneIdx);
                if (so == null || !so.gameObject.activeSelf || so.extraSetting)
                    continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb != null && pb.isHouse)
                    continue;
                Vector3 vanillaReal = CoordSpace.LocalToReal(so.transform.position);
                float dx = realPos.x - vanillaReal.x;
                float dz = realPos.z - vanillaReal.z;
                // Only hide when occupying the same pier berth (< 7m); Neverdin Berth 0 & 1 are 8.1m apart across the pier.
                if (dx * dx + dz * dz < 7.0f * 7.0f)
                    HideStoredVanillaVessel((ushort)sceneIdx, so, pb, shipyard);
            }
        }

        internal static void HideConflictingUnownedStarterVanillaVessels(IList<VesselRecord> vessels)
        {
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading ||
                vessels == null || vessels.Count == 0 || !CoordSpace.Ready)
                return;
            var activeVanilla = new HashSet<int>();
            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr != null && !vr.IsStored && vr.BoatIndex > 0 && vr.BoatIndex < FirstClonedSceneIndex)
                    activeVanilla.Add(vr.BoatIndex);
            }
            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;
            int[] starterIndices = new[] { 10, 40, 90 };
            for (int si = 0; si < starterIndices.Length; si++)
            {
                int sceneIdx = starterIndices[si];
                if (activeVanilla.Contains(sceneIdx))
                    continue;
                SaveableObject so = SaveLoadManager.instance.GetObject(sceneIdx);
                if (so == null || !so.gameObject.activeSelf)
                    continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb != null && pb.isHouse)
                    continue;
                Vector3 vanillaReal = CoordSpace.LocalToReal(so.transform.position);
                for (int vi = 0; vi < vessels.Count; vi++)
                {
                    VesselRecord other = vessels[vi];
                    if (other == null || other.IsStored || other.BoatIndex == sceneIdx) continue;
                    float dx = other.RealPos.x - vanillaReal.x;
                    float dz = other.RealPos.z - vanillaReal.z;
                    if (dx * dx + dz * dz < 7.0f * 7.0f)
                    {
                        HideStoredVanillaVessel((ushort)sceneIdx, so, pb, shipyard);
                        break;
                    }
                }
            }
        }

        internal static bool IsHiddenStoredVanillaBoat(int sceneIndex)
            => sceneIndex > 0 && sceneIndex < FirstClonedSceneIndex && _hiddenStoredVanillaBoats.ContainsKey((ushort)sceneIndex);

        internal static void HideStoredVanillaVessel(ushort boatIndex, SaveableObject so, PurchasableBoat pb, ShipyardSync shipyard)
        {
            if (so == null || boatIndex == 0 || boatIndex >= FirstClonedSceneIndex)
                return;
            UnownAndResetVanillaVessel(boatIndex, so, pb, shipyard);
            ShipyardSync.SetPurchaseUiVisible(pb, false);
            Rigidbody rb = so.GetComponent<Rigidbody>();
            bool prevKinematic = rb != null && rb.isKinematic;
            if (rb != null)
            {
                rb.velocity = Vector3.zero;
                rb.angularVelocity = Vector3.zero;
                rb.isKinematic = true;
            }
            if (so.gameObject.activeSelf)
                so.gameObject.SetActive(false);
            if (!_hiddenStoredVanillaBoats.ContainsKey(boatIndex))
                _hiddenStoredVanillaBoats[boatIndex] = prevKinematic;
        }

        public static void CaptureAllVanillaStockRigsIfNeeded(bool forceImmediate = false)
        {
            if (_anySaveLoadedInScene || GameState.playing)
                return;
            SaveLoadManager slm = SaveLoadManager.instance;
            if (slm == null) return;
            SaveableObject[] objs = slm.GetCurrentObjects();
            if (objs == null) return;
            EnsureReflection();
            int limit = Math.Min(FirstClonedSceneIndex, objs.Length);
            int nonNullCount = 0;
            for (int i = 1; i < limit; i++)
            {
                if (objs[i] != null) nonNullCount++;
            }
            if (!forceImmediate &&
                ReferenceEquals(objs, _lastStockRigScannedObjects) &&
                nonNullCount == _lastStockRigScannedObjectCount)
                return;

            int scannedBoats = 0;
            bool anyDeferred = false;
            for (int sceneIdx = 1; sceneIdx < limit; sceneIdx++)
            {
                bool haveRig = _stockRigs.ContainsKey(sceneIdx);
                bool haveProto = _prototypes.TryGetValue(sceneIdx, out HullPrototype existingProto) &&
                    existingProto != null && existingProto.Container != null && existingProto.Body != null;
                if (haveRig && haveProto)
                {
                    scannedBoats++;
                    continue;
                }
                SaveableObject so = objs[sceneIdx];
                if (so == null) continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb != null && pb.isHouse) continue;
                if (pb == null && so.GetComponent<BoatRefs>() == null) continue;
                scannedBoats++;
                if (!forceImmediate && HasPendingMastStartSails(so))
                {
                    anyDeferred = true;
                    continue;
                }
                if (!haveRig)
                    EnsureStockRigCaptured(sceneIdx, so);
                if (!haveProto)
                    EnsurePrototypeCaptured(sceneIdx, so);
            }
            if (scannedBoats > 0 && !anyDeferred)
            {
                _lastStockRigScannedObjects = objs;
                _lastStockRigScannedObjectCount = nonNullCount;
            }
        }

        private static bool HasPendingMastStartSails(SaveableObject saveable)
        {
            if (saveable == null) return false;
            Mast[] masts = saveable.GetComponentsInChildren<Mast>(true);
            if (masts == null) return false;
            for (int i = 0; i < masts.Length; i++)
            {
                Mast m = masts[i];
                if (m == null || !m.gameObject.activeInHierarchy) continue;
                bool expectsSail = m.startSailPrefab != null ||
                    (m.startSailPrefabs != null && m.startSailPrefabs.Length > 0);
                if (expectsSail && (m.sails == null || m.sails.Count == 0))
                    return true;
            }
            return false;
        }

        public static bool EnsureClone(int cloneSceneIndex, int templatePrefabIndex, Vector3 realPos, Quaternion rot,
            bool suppressDefaultSails = false)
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
            if (_prototypes.TryGetValue(templatePrefabIndex, out HullPrototype proto) &&
                proto != null && proto.Container != null && proto.Body != null)
            {
                if (templateSaveable != null)
                    EnsureStockRigCaptured(templatePrefabIndex, templateSaveable);
                return CloneFromPrototype(cloneSceneIndex, proto, templateSaveable, realPos, rot, suppressDefaultSails);
            }

            if (templateSaveable == null)
            {
                Plugin.Logger?.LogWarning("[BoatClone] Template hull sceneIndex=" + templatePrefabIndex + " is missing from SaveLoadManager.");
                return false;
            }

            EnsureStockRigCaptured(templatePrefabIndex, templateSaveable);
            return CloneTemplateCore(cloneSceneIndex, templatePrefabIndex, templateSaveable, realPos, rot, suppressDefaultSails);
        }

        public static bool EnsureVesselFromManifest(
            VesselManifestDto manifest,
            bool forcePoseUpdate = false,
            bool forceAppearanceReconcile = false)
        {
            if (manifest == null || manifest.BoatIndex < FirstClonedSceneIndex || manifest.PrefabIndex <= 0)
                return false;

            bool existed = _clones.TryGetValue(manifest.BoatIndex, out CloneEntry entry) && entry != null && entry.Body != null;
            if (!existed && !EnsureClone(manifest.BoatIndex, manifest.PrefabIndex, manifest.RealPos, manifest.Rot,
                    suppressDefaultSails: manifest.HasCustomRig))
                return false;
            _clones.TryGetValue(manifest.BoatIndex, out entry);

            SaveLoadManager slm = SaveLoadManager.instance;
            SaveableObject clonedSaveable = slm != null ? slm.GetObject(manifest.BoatIndex) : null;
            if (clonedSaveable == null)
                return false;

            uint targetGen = Math.Max(1u, manifest.Generation);
            BoatGenerationBook.Session.Set(manifest.BoatIndex, targetGen);

            if (!existed || forceAppearanceReconcile || entry == null || entry.AppliedGeneration != manifest.Generation)
            {
                bool rebuildExisting = existed && (forceAppearanceReconcile || entry == null || entry.AppliedGeneration != manifest.Generation);
                bool freshPristineClone = !existed && entry != null && entry.FromPristinePrototype;
                ApplyVesselAppearanceAndDamage(
                    clonedSaveable,
                    manifest.BoatIndex,
                    manifest.Generation,
                    manifest.PartLayout,
                    manifest.HullColors,
                    manifest.HasCustomRig,
                    manifest.Sails,
                    manifest.ModRig,
                    manifest.Damage != null ? manifest.Damage.WaterLevel : 0f,
                    manifest.Damage != null ? manifest.Damage.HullDamage : 0f,
                    manifest.Damage != null ? manifest.Damage.Oakum : 1f,
                    hasDamage: manifest.Damage != null,
                    resetUnspecifiedToDefault: (!existed && !freshPristineClone) || forceAppearanceReconcile,
                    hidePurchaseUi: false,
                    purchasable: null,
                    forceRebuild: rebuildExisting);
                if (entry != null)
                    entry.AppliedGeneration = manifest.Generation;
                BoatLocator.ForceRescan();
                BubbleClientController.ApplyManifestReefState(
                    BoatLocator.FindByIndex(manifest.BoatIndex), manifest, newlyCreated: !existed);
            }

            if ((!existed || forcePoseUpdate) && CoordSpace.Ready)
            {
                bool anchorSet = manifest.Anchor != null && manifest.Anchor.Set;
                ApplyVesselPoseAndAnchor(clonedSaveable, manifest.RealPos, manifest.Rot, resetAnchorTransform: !anchorSet);
                if (manifest.Anchor != null)
                {
                    RopeControllerAnchor anchorCtrl = clonedSaveable.GetComponentInChildren<RopeControllerAnchor>(true);
                    Anchor anc = anchorCtrl != null && anchorCtrl.joint != null
                        ? anchorCtrl.joint.GetComponent<Anchor>()
                        : (clonedSaveable.anchor != null ? clonedSaveable.anchor.GetComponent<Anchor>() : clonedSaveable.GetComponentInChildren<Anchor>(true));
                    AnchorSync.ApplyAuthoritativeAnchorState(clonedSaveable.transform, anc, anchorCtrl, anchorSet, manifest.Anchor.CurrentLength);
                }
            }

            return true;
        }

        private static void EnsureStockRigCaptured(int key, SaveableObject saveable)
        {
            if (key <= 0 || saveable == null || _stockRigs.ContainsKey(key)) return;
            SaveableBoatCustomization custom = saveable.GetComponent<SaveableBoatCustomization>();
            if (custom == null) return;
            var coop = Runtime.CoopBehaviour.Instance;
            ShipyardSync shipyard = coop != null ? coop.Shipyard : null;
            bool prevReadingActual = false;
            if (shipyard != null)
            {
                prevReadingActual = shipyard.ReadingActual;
                shipyard.ReadingActual = true;
            }
            try
            {
                SaveBoatCustomizationData data = custom.GetData();
                BoatRefs refs = custom.GetComponent<BoatRefs>();
                var installed = new List<bool>();
                if (refs != null && refs.masts != null)
                {
                    for (int m = 0; m < refs.masts.Length; m++)
                    {
                        Mast mast = refs.masts[m];
                        if (mast == null || !mast.gameObject.activeSelf || mast.sails == null) continue;
                        for (int s = 0; s < mast.sails.Count; s++)
                        {
                            GameObject sailObj = mast.sails[s];
                            Sail sail = sailObj != null ? sailObj.GetComponent<Sail>() : null;
                            installed.Add(sail != null && sail.IsInstalled());
                        }
                    }
                }
                var sailsList = new List<NetSailConfiguration>();
                if (data != null && data.sails != null)
                {
                    bool filterInstalled = installed.Count == data.sails.Count;
                    for (int i = 0; i < data.sails.Count; i++)
                    {
                        if (filterInstalled && !installed[i]) continue;
                        SaveSailData s = data.sails[i];
                        sailsList.Add(new NetSailConfiguration
                        {
                            Prefab = s.prefabIndex,
                            Mast = s.mastIndex,
                            Height = s.installHeight,
                            MinAngle = s.minAngle,
                            MaxAngle = s.maxAngle,
                            Health = s.health,
                            Color = s.sailColor,
                            ScaleY = s.scaleY,
                            ScaleZ = s.scaleZ,
                        });
                    }
                }
                if (sailsList.Count == 0 && HasPendingMastStartSails(saveable))
                    return;

                int[] stockParts = null;
                BoatCustomParts customParts = saveable.GetComponent<BoatCustomParts>();
                if (customParts != null && customParts.availableParts != null && customParts.availableParts.Count > 0)
                {
                    stockParts = new int[customParts.availableParts.Count];
                    for (int p = 0; p < customParts.availableParts.Count; p++)
                        stockParts[p] = customParts.availableParts[p] != null ? customParts.availableParts[p].activeOption : 0;
                }
                int[] stockColors = null;
                BoatCustomColors customColors = saveable.GetComponent<BoatCustomColors>();
                if (customColors != null)
                {
                    try
                    {
                        int[] curColors = customColors.GetCurrentColors();
                        if (curColors != null && curColors.Length > 0)
                            stockColors = (int[])curColors.Clone();
                    }
                    catch { }
                }
                string modRig = ShipyardExpansionRig.Capture(custom);
                _stockRigs[key] = new StockRigSnapshot
                {
                    Sails = sailsList.ToArray(),
                    ModRig = modRig ?? "",
                    PartLayout = stockParts,
                    HullColors = stockColors,
                };
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[BoatClone] Failed to capture stock rig for #" + key + ": " + e.Message);
            }
            finally
            {
                if (shipyard != null)
                    shipyard.ReadingActual = prevReadingActual;
            }
        }

        private static void ApplyVesselAppearanceAndDamage(
            SaveableObject saveable,
            ushort boatIndex,
            uint generation,
            int[] partLayout,
            int[] hullColors,
            bool hasCustomRig,
            NetSailConfiguration[] sails,
            string modRig,
            float waterLevel,
            float hullDamage,
            float oakum,
            bool hasDamage,
            bool resetUnspecifiedToDefault,
            bool hidePurchaseUi,
            PurchasableBoat purchasable,
            bool forceRebuild)
        {
            if (saveable == null) return;
            if (boatIndex < FirstClonedSceneIndex)
                EnsureStockRigCaptured(boatIndex, saveable);
            saveable.extraSetting = true;
            if (hidePurchaseUi && purchasable != null)
            {
                try
                {
                    GameObject ui = _purchaseBoatUi?.GetValue(purchasable) as GameObject;
                    if (ui != null) ui.SetActive(false);
                }
                catch { }
            }

            if (hasDamage)
            {
                saveable.extraValue = waterLevel;
                saveable.extraValue1 = hullDamage;
                saveable.extraValue2 = oakum;
            }
            else if (resetUnspecifiedToDefault)
            {
                saveable.extraValue = 0f;
                saveable.extraValue1 = 0f;
                saveable.extraValue2 = 1f;
            }

            BoatDamage damage = saveable.GetComponent<BoatDamage>();
            if (damage != null)
            {
                if (hasDamage)
                {
                    damage.waterLevel = waterLevel;
                    damage.hullDamage = hullDamage;
                    damage.oakum = oakum;
                    if (waterLevel < 0.99f)
                        damage.sunk = false;
                }
                else if (resetUnspecifiedToDefault)
                {
                    damage.waterLevel = 0f;
                    damage.hullDamage = 0f;
                    damage.oakum = 1f;
                    damage.sunk = false;
                }
            }

            StockRigSnapshot stockRig = null;
            if (resetUnspecifiedToDefault)
            {
                if (!_stockRigs.TryGetValue(boatIndex, out stockRig) &&
                    _clones.TryGetValue(boatIndex, out CloneEntry cloneEntry) &&
                    cloneEntry != null)
                {
                    _stockRigs.TryGetValue(cloneEntry.PrefabIndex, out stockRig);
                }
            }

            BoatCustomParts parts = saveable.GetComponent<BoatCustomParts>();
            if (parts != null && parts.availableParts != null)
            {
                int[] stockParts = stockRig != null ? stockRig.PartLayout : null;
                if (partLayout != null && partLayout.Length > 0)
                {
                    int count = Math.Min(partLayout.Length, parts.availableParts.Count);
                    for (int i = 0; i < count; i++)
                    {
                        if (parts.availableParts[i] != null)
                            parts.availableParts[i].activeOption = partLayout[i];
                    }
                    if (resetUnspecifiedToDefault)
                    {
                        for (int i = count; i < parts.availableParts.Count; i++)
                        {
                            if (parts.availableParts[i] != null)
                                parts.availableParts[i].activeOption =
                                    (stockParts != null && i < stockParts.Length) ? stockParts[i] : 0;
                        }
                    }
                    parts.RefreshParts();
                }
                else if (resetUnspecifiedToDefault && stockParts != null && stockParts.Length > 0)
                {
                    int count = Math.Min(stockParts.Length, parts.availableParts.Count);
                    for (int i = 0; i < count; i++)
                    {
                        if (parts.availableParts[i] != null)
                            parts.availableParts[i].activeOption = stockParts[i];
                    }
                    parts.RefreshParts();
                }
            }

            BoatCustomColors colors = saveable.GetComponent<BoatCustomColors>();
            if (colors != null)
            {
                int srcLen = hullColors != null ? hullColors.Length : 0;
                if (srcLen > 0 || resetUnspecifiedToDefault)
                {
                    int[] curColors = null;
                    try { curColors = colors.GetCurrentColors(); } catch { }
                    if (curColors != null)
                    {
                        int[] fallbackColors = (srcLen == 0 && stockRig != null) ? stockRig.HullColors : null;
                        int fallbackLen = fallbackColors != null ? fallbackColors.Length : 0;
                        int targetLen = Math.Max(5, Math.Max(curColors.Length, Math.Max(srcLen, fallbackLen)));
                        var arr = new int[targetLen];
                        for (int i = 0; i < targetLen; i++) arr[i] = -1;
                        if (srcLen > 0)
                            Array.Copy(hullColors, arr, srcLen);
                        else if (fallbackLen > 0)
                            Array.Copy(fallbackColors, arr, fallbackLen);
                        colors.LoadColors(arr);
                    }
                }
            }

            if (hasCustomRig)
            {
                ApplyRigFromConfig(saveable, sails, modRig);
            }
            else if (resetUnspecifiedToDefault && stockRig != null && stockRig.Sails != null && stockRig.Sails.Length > 0)
            {
                ApplyRigFromConfig(saveable, stockRig.Sails, stockRig.ModRig);
            }

            BoatGenerationBook.Session.Set(boatIndex, Math.Max(1u, generation));
            if (forceRebuild)
            {
                var coop = Runtime.CoopBehaviour.Instance;
                if (coop != null && coop.Shipyard != null && coop.Shipyard.RebuildHull != null)
                    coop.Shipyard.RebuildHull(boatIndex);
            }
        }

        private static void ApplyVesselPoseAndAnchor(SaveableObject saveable, Vector3 realPos, Quaternion rot, bool resetAnchorTransform)
        {
            if (saveable == null || !CoordSpace.Ready) return;
            Vector3 localPos = CoordSpace.RealToLocal(realPos);
            Rigidbody rb = saveable.GetComponent<Rigidbody>();
            if (rb != null)
            {
                rb.position = localPos;
                rb.rotation = rot;
                if (!rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
            saveable.transform.SetPositionAndRotation(localPos, rot);

            if (resetAnchorTransform && saveable.anchor != null)
            {
                ConfigurableJoint anchorJoint = saveable.anchor.GetComponent<ConfigurableJoint>();
                Vector3 anchorOffset = anchorJoint != null ? anchorJoint.connectedAnchor : new Vector3(0f, 0.5f, 1.5f);
                saveable.anchor.transform.SetPositionAndRotation(
                    saveable.transform.TransformPoint(anchorOffset),
                    rot);
            }
            else if (!resetAnchorTransform && saveable.anchor != null)
            {
                Vector3 anchorDelta = saveable.anchor.transform.position - localPos;
                if (anchorDelta.sqrMagnitude > 180f * 180f)
                {
                    ConfigurableJoint anchorJoint = saveable.anchor.GetComponent<ConfigurableJoint>();
                    Vector3 anchorOffset = anchorJoint != null ? anchorJoint.connectedAnchor : new Vector3(0f, 0.5f, 1.5f);
                    saveable.anchor.transform.SetPositionAndRotation(
                        saveable.transform.TransformPoint(anchorOffset) - Vector3.up * 4f,
                        rot);
                }
            }
        }

        public static void MarkBootstrapApplied(int cloneSceneIndex, uint generation)
        {
            if (_clones.TryGetValue(cloneSceneIndex, out CloneEntry entry) && entry != null)
                entry.AppliedGeneration = generation;
            if (cloneSceneIndex > 0 && cloneSceneIndex <= ushort.MaxValue)
                BoatGenerationBook.Session.Set((ushort)cloneSceneIndex, Math.Max(1u, generation));
        }

        public static void ApplyManifestToVanillaVesselIfLoaded(VesselManifestDto manifest)
        {
            if (manifest == null || manifest.BoatIndex == 0 || manifest.BoatIndex >= FirstClonedSceneIndex)
                return;
            uint targetGen = Math.Max(1u, manifest.Generation);
            if (SaveLoadManager.instance != null && GameState.playing && !GameState.currentlyLoading)
            {
                SaveableObject so = SaveLoadManager.instance.GetObject(manifest.BoatIndex);
                bool wasHidden = UnhideStoredVanillaVessel(manifest.BoatIndex, so);
                bool needsApply = wasHidden ||
                    BoatGenerationBook.Session.Get(manifest.BoatIndex) != targetGen ||
                    (so != null && !so.extraSetting);
                if (needsApply && so != null)
                {
                    PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                    if (pb == null || !pb.isHouse)
                    {
                        ApplyVesselAppearanceAndDamage(
                            so,
                            manifest.BoatIndex,
                            targetGen,
                            manifest.PartLayout,
                            manifest.HullColors,
                            manifest.HasCustomRig,
                            manifest.Sails,
                            manifest.ModRig,
                            manifest.Damage != null ? manifest.Damage.WaterLevel : 0f,
                            manifest.Damage != null ? manifest.Damage.HullDamage : 0f,
                            manifest.Damage != null ? manifest.Damage.Oakum : 1f,
                            hasDamage: manifest.Damage != null,
                            resetUnspecifiedToDefault: false,
                            hidePurchaseUi: true,
                            purchasable: pb,
                            forceRebuild: true);
                        bool anchorSet = manifest.Anchor != null && manifest.Anchor.Set;
                        ApplyVesselPoseAndAnchor(so, manifest.RealPos, manifest.Rot, resetAnchorTransform: !anchorSet);
                        if (manifest.Anchor != null)
                        {
                            RopeControllerAnchor anchorCtrl = so.GetComponentInChildren<RopeControllerAnchor>(true);
                            Anchor anc = anchorCtrl != null && anchorCtrl.joint != null
                                ? anchorCtrl.joint.GetComponent<Anchor>()
                                : (so.anchor != null ? so.anchor.GetComponent<Anchor>() : so.GetComponentInChildren<Anchor>(true));
                            AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anc, anchorCtrl, anchorSet, manifest.Anchor.CurrentLength);
                        }
                        if (wasHidden) BoatLocator.ForceRescan();
                        BubbleClientController.ApplyManifestReefState(BoatLocator.FindByIndex(manifest.BoatIndex), manifest);
                        return;
                    }
                }
            }
            BoatGenerationBook.Session.Set(manifest.BoatIndex, targetGen);
        }

        private static void ApplyRigFromConfig(SaveableObject clonedSaveable, NetSailConfiguration[] sails, string modRig)
        {
            if (clonedSaveable == null) return;
            BoatRefs refs = clonedSaveable.GetComponent<BoatRefs>();
            if (refs != null && refs.masts != null)
            {
                HashSet<Transform> protectedHullAtts = CollectMastAttachments(refs.masts);
                for (int m = 0; m < refs.masts.Length; m++)
                {
                    Mast mast = refs.masts[m];
                    if (mast != null)
                    {
                        // Prevent Mast.Start() from spawning duplicate default sails on the next frame
                        // when ApplyRigFromConfig runs on a freshly instantiated clone.
                        mast.startSailPrefab = null;
                        mast.startSailPrefabs = Array.Empty<GameObject>();
                        if (mast.sails != null)
                        {
                            GameObject[] existingSails = mast.sails.ToArray();
                            for (int si = 0; si < existingSails.Length; si++)
                            {
                                GameObject oldSail = existingSails[si];
                                if (oldSail == null) continue;
                                mast.sails.Remove(oldSail);
                                DestroySailAndSatellites(oldSail, cloneRoot: null, protectedHullAtts);
                            }
                            mast.sails.Clear();
                        }
                        if (_mastDetachAllRopes != null)
                        {
                            try { _mastDetachAllRopes.Invoke(mast, null); } catch { }
                        }
                        try { mast.UpdateWinchesEnabled(); } catch { }
                    }
                }
                if (sails != null && PrefabsDirectory.instance != null && PrefabsDirectory.instance.sails != null)
                {
                    for (int s = 0; s < sails.Length; s++)
                    {
                        NetSailConfiguration sc = sails[s];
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
            if (custom != null)
                ShipyardExpansionRig.Apply(custom, modRig ?? "");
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

        private static void EnsurePrototypeCaptured(int prefabIndex, SaveableObject templateSaveable)
        {
            if (prefabIndex <= 0 || prefabIndex >= FirstClonedSceneIndex || templateSaveable == null)
                return;
            if (_prototypes.TryGetValue(prefabIndex, out HullPrototype existing) &&
                existing != null && existing.Container != null && existing.Body != null)
                return;

            EnsureReflection();
            GameObject templateBody = templateSaveable.gameObject;
            if (templateBody == null) return;

            if (_prototypeRoot == null)
            {
                _prototypeRoot = new GameObject("CoopBoatPrototypes");
                _prototypeRoot.SetActive(false);
            }

            GameObject container = new GameObject("Proto_" + prefabIndex);
            container.transform.SetParent(_prototypeRoot.transform, false);

            GameObject protoBody = null;
            GameObject protoWalkColObj = null;
            GameObject protoAnchorObj = null;
            try
            {
                BoatMooringRopes templateMoorings = templateBody.GetComponent<BoatMooringRopes>();
                PickupableBoatMooringRope[] templateRopes = templateMoorings != null ? templateMoorings.ropes : null;
                Anchor templateAnchor = templateSaveable.anchor;
                if (templateAnchor == null && templateMoorings != null)
                    templateAnchor = templateMoorings.anchor;

                // 1. Instantiate pristine hull body inside inactive prototype container.
                protoBody = UnityEngine.Object.Instantiate(templateBody, container.transform);
                protoBody.name = templateBody.name;
                int bodyChildIdx = protoBody.transform.GetSiblingIndex();

                var bodyTransformMap = new Dictionary<Transform, Transform>();
                MapHierarchyRecursive(templateBody.transform, protoBody.transform, bodyTransformMap);

                SaveablePrefab[] copiedItems = protoBody.GetComponentsInChildren<SaveablePrefab>(true);
                if (copiedItems != null)
                {
                    for (int i = 0; i < copiedItems.Length; i++)
                        if (copiedItems[i] != null && copiedItems[i].gameObject != protoBody)
                            UnityEngine.Object.DestroyImmediate(copiedItems[i].gameObject);
                }
                StripRuntimeOnlyObjects(protoBody.transform);

                BoatImpactSoundsCollider[] copiedImpactCols = protoBody.GetComponents<BoatImpactSoundsCollider>();
                if (copiedImpactCols != null)
                {
                    for (int i = 0; i < copiedImpactCols.Length; i++)
                        if (copiedImpactCols[i] != null)
                            UnityEngine.Object.DestroyImmediate(copiedImpactCols[i]);
                }

                SaveableObject protoSaveable = protoBody.GetComponent<SaveableObject>();
                if (protoSaveable == null)
                    throw new InvalidOperationException("Template hull missing SaveableObject.");
                protoSaveable.sceneIndex = 0;
                protoSaveable.extraSetting = false;
                ResetSaveableFlags(protoSaveable);

                // 2. Clone walkCol and remap internal hull -> walkCol links inside container.
                BoatRefs protoRefs = protoBody.GetComponent<BoatRefs>();
                Transform walkColParent = null;
                Vector3 walkColBasePos = Vector3.zero;
                Quaternion walkColBaseRot = Quaternion.identity;
                int walkColChildIdx = -1;
                Rigidbody protoHullRb = protoBody.GetComponent<Rigidbody>();

                if (protoRefs != null && protoRefs.walkCol != null)
                {
                    Transform templateWalkCol = protoRefs.walkCol;
                    walkColParent = templateWalkCol.parent;
                    walkColBasePos = templateWalkCol.position;
                    walkColBaseRot = templateWalkCol.rotation;

                    protoWalkColObj = UnityEngine.Object.Instantiate(templateWalkCol.gameObject, container.transform);
                    protoWalkColObj.name = templateWalkCol.name;
                    walkColChildIdx = protoWalkColObj.transform.GetSiblingIndex();

                    var walkMap = new Dictionary<Transform, Transform>();
                    MapHierarchyRecursive(templateWalkCol, protoWalkColObj.transform, walkMap);
                    StripRuntimeOnlyObjects(protoWalkColObj.transform);
                    protoRefs.walkCol = protoWalkColObj.transform;

                    BoatEmbarkCollider[] embarkCols = protoBody.GetComponentsInChildren<BoatEmbarkCollider>(true);
                    if (embarkCols != null)
                    {
                        for (int i = 0; i < embarkCols.Length; i++)
                        {
                            BoatEmbarkCollider ec = embarkCols[i];
                            if (ec != null && ec.walkCollider != null &&
                                walkMap.TryGetValue(ec.walkCollider, out Transform mapped) && mapped != null)
                                ec.walkCollider = mapped;
                        }
                    }

                    BoatPartOption[] partOpts = protoBody.GetComponentsInChildren<BoatPartOption>(true);
                    if (partOpts != null)
                    {
                        for (int i = 0; i < partOpts.Length; i++)
                        {
                            BoatPartOption po = partOpts[i];
                            if (po != null && po.walkColObject != null &&
                                walkMap.TryGetValue(po.walkColObject.transform, out Transform mappedWalkObj) && mappedWalkObj != null)
                                po.walkColObject = mappedWalkObj.gameObject;
                        }
                    }

                    Mast[] protoMasts = protoBody.GetComponentsInChildren<Mast>(true);
                    HashSet<Transform> protectedHullAtts = CollectMastAttachments(protoMasts);
                    if (protoMasts != null)
                    {
                        for (int i = 0; i < protoMasts.Length; i++)
                        {
                            Mast m = protoMasts[i];
                            if (m == null) continue;
                            m.shipRigidbody = protoHullRb;
                            if (m.walkColMast != null &&
                                walkMap.TryGetValue(m.walkColMast, out Transform mappedMast) && mappedMast != null)
                                m.walkColMast = mappedMast;
                            DestroyCopiedSails(m, protoBody.transform, protectedHullAtts);
                        }
                    }
                    protoRefs.masts = Array.Empty<Mast>();
                    StripOrphanedSailControllers(protoBody.transform, protectedHullAtts);
                }
                else
                {
                    Mast[] protoMasts = protoBody.GetComponentsInChildren<Mast>(true);
                    HashSet<Transform> protectedHullAtts = CollectMastAttachments(protoMasts);
                    if (protoMasts != null)
                    {
                        for (int i = 0; i < protoMasts.Length; i++)
                        {
                            Mast m = protoMasts[i];
                            if (m == null) continue;
                            m.shipRigidbody = protoHullRb;
                            DestroyCopiedSails(m, protoBody.transform, protectedHullAtts);
                        }
                    }
                    if (protoRefs != null)
                        protoRefs.masts = Array.Empty<Mast>();
                    StripOrphanedSailControllers(protoBody.transform, protectedHullAtts);
                }

                // 3. Reattach any moored ropes back onto protoBody at exact coil poses.
                var ropeRemap = new Dictionary<PickupableBoatMooringRope, PickupableBoatMooringRope>();
                BoatMooringRopes protoMoorings = protoBody.GetComponent<BoatMooringRopes>();
                if (protoMoorings != null)
                {
                    protoMoorings.mooringFront = null;
                    protoMoorings.mooringBack = null;
                    if (protoMoorings.mooringSet != null && protoMoorings.mooringSet.ropes != null)
                    {
                        int ropeCount = protoMoorings.mooringSet.ropes.Length;
                        protoMoorings.ropes = new PickupableBoatMooringRope[ropeCount];
                        for (int i = 0; i < ropeCount; i++)
                        {
                            SaveableObject ropeSo = protoMoorings.mooringSet.ropes[i];
                            if (ropeSo == null) continue;
                            PickupableBoatMooringRope srcTemplateRope = (templateRopes != null && i < templateRopes.Length) ? templateRopes[i] : null;
                            if (!ropeSo.transform.IsChildOf(protoBody.transform))
                            {
                                Transform targetParent = protoMoorings.mooringSet.transform;
                                if (srcTemplateRope != null && _ropeInitialParent != null)
                                {
                                    var origParent = _ropeInitialParent.GetValue(srcTemplateRope) as Transform;
                                    if (origParent != null && bodyTransformMap.TryGetValue(origParent, out Transform mappedParent))
                                        targetParent = mappedParent;
                                }
                                GameObject dupRopeObj = UnityEngine.Object.Instantiate(ropeSo.gameObject, targetParent);
                                dupRopeObj.name = ropeSo.name;
                                MapHierarchyRecursive(ropeSo.transform, dupRopeObj.transform, bodyTransformMap);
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
                                protoMoorings.mooringSet.ropes[i] = ropeSo;
                            }

                            ropeSo.sceneIndex = 0;
                            ropeSo.extraSetting = false;
                            ResetSaveableFlags(ropeSo);

                            PickupableBoatMooringRope protoRope = ropeSo.GetComponent<PickupableBoatMooringRope>();
                            protoMoorings.ropes[i] = protoRope;
                            if (protoRope != null)
                            {
                                protoRope.held = null;
                                if (protoRope.gameObject.layer == 2) protoRope.gameObject.layer = 0;
                                Collider ropeCol = protoRope.GetComponent<Collider>();
                                if (ropeCol != null) ropeCol.enabled = true;
                                if (srcTemplateRope != null)
                                    ropeRemap[srcTemplateRope] = protoRope;
                                if (_ropeSpring != null) _ropeSpring.SetValue(protoRope, null);
                                if (_ropeInitialParent != null) _ropeInitialParent.SetValue(protoRope, protoRope.transform.parent);
                                if (_ropeBoatRb != null && protoHullRb != null) _ropeBoatRb.SetValue(protoRope, protoHullRb);
                                if (srcTemplateRope != null)
                                {
                                    if (_ropeInitialPos != null && _ropeInitialPos.GetValue(srcTemplateRope) is Vector3 v)
                                        protoRope.transform.localPosition = v;
                                    if (_ropeInitialRot != null && _ropeInitialRot.GetValue(srcTemplateRope) is Quaternion q)
                                        protoRope.transform.localRotation = q;
                                }
                            }
                        }
                    }
                }

                MooringRopeLengthAdjuster[] protoAdjusters = protoBody.GetComponentsInChildren<MooringRopeLengthAdjuster>(true);
                if (protoAdjusters != null)
                {
                    for (int a = 0; a < protoAdjusters.Length; a++)
                    {
                        MooringRopeLengthAdjuster adj = protoAdjusters[a];
                        if (adj == null) continue;
                        adj.held = null;
                        if (adj.gameObject.layer == 2) adj.gameObject.layer = 0;
                        if (adj.mooringRope != null && ropeRemap.TryGetValue(adj.mooringRope, out PickupableBoatMooringRope remappedRope))
                        {
                            adj.mooringRope = remappedRope;
                            if (_ropeLengthAdjuster != null)
                                _ropeLengthAdjuster.SetValue(remappedRope, adj);
                        }
                    }
                }
                PickupableItem[] protoPickups = protoBody.GetComponentsInChildren<PickupableItem>(true);
                if (protoPickups != null)
                {
                    for (int p = 0; p < protoPickups.Length; p++)
                    {
                        if (protoPickups[p] == null) continue;
                        protoPickups[p].held = null;
                        if (protoPickups[p].gameObject.layer == 2) protoPickups[p].gameObject.layer = 0;
                    }
                }
                SaveableObject[] protoChildSaveables = protoBody.GetComponentsInChildren<SaveableObject>(true);
                if (protoChildSaveables != null)
                {
                    for (int i = 0; i < protoChildSaveables.Length; i++)
                    {
                        if (protoChildSaveables[i] == null) continue;
                        protoChildSaveables[i].sceneIndex = 0;
                        protoChildSaveables[i].extraSetting = false;
                        ResetSaveableFlags(protoChildSaveables[i]);
                    }
                }

                // 4. Clone Anchor into container and link serialized references inside container.
                int anchorChildIdx = -1;
                if (templateAnchor != null && protoHullRb != null)
                {
                    protoAnchorObj = UnityEngine.Object.Instantiate(templateAnchor.gameObject, container.transform);
                    protoAnchorObj.name = templateAnchor.name;
                    anchorChildIdx = protoAnchorObj.transform.GetSiblingIndex();
                    MapHierarchyRecursive(templateAnchor.transform, protoAnchorObj.transform, bodyTransformMap);

                    Anchor protoAnchor = protoAnchorObj.GetComponent<Anchor>();
                    ConfigurableJoint protoJoint = protoAnchorObj.GetComponent<ConfigurableJoint>();
                    if (protoJoint != null)
                        protoJoint.connectedBody = protoHullRb;
                    if (protoAnchor != null)
                    {
                        if (_anchorSet != null) _anchorSet.SetValue(protoAnchor, false);
                        SaveableObject anchorSo = protoAnchorObj.GetComponent<SaveableObject>();
                        if (anchorSo != null)
                        {
                            anchorSo.sceneIndex = 0;
                            anchorSo.extraSetting = false;
                            ResetSaveableFlags(anchorSo);
                        }
                        protoSaveable.anchor = protoAnchor;
                        if (protoMoorings != null)
                            protoMoorings.anchor = protoAnchor;

                        RopeControllerAnchor rca = protoBody.GetComponentInChildren<RopeControllerAnchor>(true);
                        if (rca != null)
                        {
                            rca.joint = protoJoint;
                            if (_anchorControllerRopeEffect != null)
                            {
                                var origRope = _anchorControllerRopeEffect.GetValue(rca) as RopeEffect;
                                if (origRope != null && bodyTransformMap.TryGetValue(origRope.transform, out Transform mappedAnchorTransform))
                                {
                                    RopeEffect mappedRe = mappedAnchorTransform.GetComponent<RopeEffect>();
                                    if (mappedRe != null)
                                        _anchorControllerRopeEffect.SetValue(rca, mappedRe);
                                }
                            }
                        }
                    }
                }

                // Remap cross-object RopeEffect attachments and strip any copied ClothRopes across the entire prototype.
                foreach (var effect in container.GetComponentsInChildren<RopeEffect>(true))
                    if (effect.attachment != null && bodyTransformMap.TryGetValue(effect.attachment, out Transform attachment) && attachment != null)
                        effect.attachment = attachment;
                foreach (var cloth in container.GetComponentsInChildren<ClothRope>(true))
                    if (cloth != null && cloth.gameObject != protoBody && cloth.gameObject != container)
                        UnityEngine.Object.DestroyImmediate(cloth.gameObject);
                foreach (var outline in container.GetComponentsInChildren<cakeslice.Outline>(true))
                    if (outline != null)
                        UnityEngine.Object.DestroyImmediate(outline);

                // Prune copied sail HingeJoints from BoatHorizon before first clone.
                BoatHorizon protoHorizon = protoBody.GetComponentInChildren<BoatHorizon>(true);
                if (protoHorizon != null && protoHorizon.sails != null)
                {
                    var joints = protoHorizon.sails;
                    var retained = new List<HingeJoint>(joints.Length);
                    for (int i = 0; i < joints.Length - 1; i++)
                        if (joints[i] != null && joints[i].transform.IsChildOf(protoBody.transform))
                            retained.Add(joints[i]);
                    if (joints.Length > 0)
                    {
                        HingeJoint last = joints[joints.Length - 1];
                        retained.Add(last != null && last.transform.IsChildOf(protoBody.transform) ? last : null);
                    }
                    protoHorizon.sails = retained.ToArray();
                }

                // Capture bare physics baselines before any save/cargo mutates the scene template.
                float baseMass = 0f;
                BoatMass templateMass = templateBody.GetComponent<BoatMass>();
                if (templateMass != null && _boatMassSelfMass != null && _boatMassSelfMass.GetValue(templateMass) is float rawMass && rawMass > 0f)
                {
                    baseMass = rawMass;
                    if (protoHullRb != null) protoHullRb.mass = baseMass;
                }
                else if (protoHullRb != null && protoHullRb.mass > 0f)
                {
                    baseMass = protoHullRb.mass;
                }

                Crest.BoatProbes templateProbes = templateBody.GetComponent<Crest.BoatProbes>();
                Crest.BoatProbes protoProbes = protoBody.GetComponent<Crest.BoatProbes>();
                bool probesAlreadyScaled = templateProbes != null &&
                    templateProbes.appliedBuoyancyForces != null &&
                    templateProbes.appliedBuoyancyForces.Length > 0;
                if (probesAlreadyScaled && protoProbes != null && _boatProbesCustomScale != null)
                    _boatProbesCustomScale.SetValue(protoProbes, Vector3.one);

                float baseBuoyancy = 0f;
                BoatDamage templateDamage = templateBody.GetComponent<BoatDamage>();
                if (templateDamage != null && _boatDamageBaseBuoyancy != null && _boatDamageBaseBuoyancy.GetValue(templateDamage) is float rawBuoy && rawBuoy > 0f)
                {
                    baseBuoyancy = rawBuoy;
                    if (protoProbes != null) protoProbes._forceMultiplier = baseBuoyancy;
                }
                else if (protoProbes != null && protoProbes._forceMultiplier > 0f)
                {
                    baseBuoyancy = protoProbes._forceMultiplier;
                }

                BoatDamage protoDamage = protoBody.GetComponent<BoatDamage>();
                if (protoDamage != null)
                {
                    protoDamage.waterLevel = 0f;
                    protoDamage.hullDamage = 0f;
                    protoDamage.oakum = 1f;
                    protoDamage.sunk = false;
                }

                _prototypes[prefabIndex] = new HullPrototype
                {
                    PrefabIndex = prefabIndex,
                    Container = container,
                    Body = protoBody,
                    WalkCol = protoWalkColObj,
                    AnchorObj = protoAnchorObj,
                    BodyChildIndex = bodyChildIdx,
                    WalkColChildIndex = walkColChildIdx,
                    AnchorChildIndex = anchorChildIdx,
                    WalkColParent = walkColParent,
                    WalkColBasePos = walkColBasePos,
                    WalkColBaseRot = walkColBaseRot,
                    BaseMass = baseMass,
                    BaseBuoyancy = baseBuoyancy,
                    ProbesAlreadyScaled = probesAlreadyScaled,
                };
                Plugin.Logger?.LogInfo("[BoatClone] Captured pristine hull prototype for prefab=#" + prefabIndex +
                    " (mass=" + baseMass.ToString("F0") + ", buoy=" + baseBuoyancy.ToString("F2") +
                    ", probesScaled=" + probesAlreadyScaled + ")");
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[BoatClone] Failed to capture pristine prototype for #" + prefabIndex + ": " + ex.Message);
                if (container != null)
                    UnityEngine.Object.Destroy(container);
            }
        }

        private static bool CloneFromPrototype(
            int cloneSceneIndex,
            HullPrototype proto,
            SaveableObject liveTemplateRef,
            Vector3 realPos,
            Quaternion rotation,
            bool suppressDefaultSails)
        {
            Transform shiftingWorld = Refs.shiftingWorld;
            if (shiftingWorld == null && liveTemplateRef != null)
                shiftingWorld = liveTemplateRef.transform.parent;

            Transform walkColParent = proto.WalkColParent;
            if (walkColParent == null && liveTemplateRef != null)
            {
                BoatRefs liveRefs = liveTemplateRef.GetComponent<BoatRefs>();
                if (liveRefs != null && liveRefs.walkCol != null)
                    walkColParent = liveRefs.walkCol.parent;
            }

            GameObject staging = new GameObject("CoopBoatCloneStaging_" + cloneSceneIndex);
            staging.SetActive(false);

            GameObject clonedContainer = null;
            GameObject clonedBody = null;
            GameObject clonedWalkColObj = null;
            GameObject clonedAnchorObj = null;
            GameObject anchorDummyParent = null;

            try
            {
                // Single-root Instantiate remaps every serialized reference across Body, WalkCol, and Anchor in native code.
                clonedContainer = UnityEngine.Object.Instantiate(proto.Container, staging.transform);
                Transform cTr = clonedContainer.transform;
                if (proto.BodyChildIndex < 0 || proto.BodyChildIndex >= cTr.childCount)
                    throw new InvalidOperationException("Prototype missing body child.");
                clonedBody = cTr.GetChild(proto.BodyChildIndex).gameObject;
                if (proto.WalkColChildIndex >= 0 && proto.WalkColChildIndex < cTr.childCount)
                    clonedWalkColObj = cTr.GetChild(proto.WalkColChildIndex).gameObject;
                if (proto.AnchorChildIndex >= 0 && proto.AnchorChildIndex < cTr.childCount)
                    clonedAnchorObj = cTr.GetChild(proto.AnchorChildIndex).gameObject;

                clonedBody.name = proto.Body.name + "_CoopClone_" + cloneSceneIndex;
                clonedBody.transform.SetPositionAndRotation(CoordSpace.RealToLocal(realPos), rotation);

                SaveableObject clonedSaveable = clonedBody.GetComponent<SaveableObject>();
                if (clonedSaveable == null)
                    throw new InvalidOperationException("Prototype hull missing SaveableObject.");
                clonedSaveable.sceneIndex = cloneSceneIndex;
                clonedSaveable.extraSetting = false;
                ResetSaveableFlags(clonedSaveable);

                if (suppressDefaultSails)
                {
                    Mast[] clonedMasts = clonedBody.GetComponentsInChildren<Mast>(true);
                    if (clonedMasts != null)
                    {
                        for (int i = 0; i < clonedMasts.Length; i++)
                        {
                            Mast m = clonedMasts[i];
                            if (m == null) continue;
                            m.startSailPrefab = null;
                            m.startSailPrefabs = Array.Empty<GameObject>();
                        }
                    }
                }

                // Assign unique sceneIndices and reset non-serialized mooring fields.
                Rigidbody clonedHullRb = clonedBody.GetComponent<Rigidbody>();
                BoatMooringRopes clonedMoorings = clonedBody.GetComponent<BoatMooringRopes>();
                var registeredIndices = new List<int> { cloneSceneIndex };
                if (clonedMoorings != null)
                {
                    clonedMoorings.mooringFront = null;
                    clonedMoorings.mooringBack = null;
                    if (clonedMoorings.mooringSet != null && clonedMoorings.mooringSet.ropes != null)
                    {
                        int ropeCount = clonedMoorings.mooringSet.ropes.Length;
                        if (clonedMoorings.ropes == null || clonedMoorings.ropes.Length != ropeCount)
                            clonedMoorings.ropes = new PickupableBoatMooringRope[ropeCount];
                        for (int i = 0; i < ropeCount; i++)
                        {
                            SaveableObject ropeSo = clonedMoorings.mooringSet.ropes[i];
                            if (ropeSo == null) continue;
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
                                if (_ropeSpring != null) _ropeSpring.SetValue(clonedRope, null);
                                if (_ropeInitialParent != null) _ropeInitialParent.SetValue(clonedRope, clonedRope.transform.parent);
                                if (_ropeBoatRb != null && clonedHullRb != null) _ropeBoatRb.SetValue(clonedRope, clonedHullRb);
                            }
                        }
                    }
                }

                MooringRopeLengthAdjuster[] clonedAdjusters = clonedBody.GetComponentsInChildren<MooringRopeLengthAdjuster>(true);
                if (clonedAdjusters != null)
                {
                    for (int a = 0; a < clonedAdjusters.Length; a++)
                    {
                        MooringRopeLengthAdjuster adj = clonedAdjusters[a];
                        if (adj == null) continue;
                        adj.held = null;
                        if (adj.gameObject.layer == 2) adj.gameObject.layer = 0;
                        if (adj.mooringRope != null && _ropeLengthAdjuster != null)
                            _ropeLengthAdjuster.SetValue(adj.mooringRope, adj);
                    }
                }

                AssignRemainingChildSaveableIndices(clonedBody, clonedSaveable, cloneSceneIndex, registeredIndices);

                // Position cloned WalkCol in an isolated horizontal/vertical slot.
                Transform clonedWalkCol = null;
                if (clonedWalkColObj != null)
                {
                    int slotOrdinal = ((cloneSceneIndex - FirstClonedSceneIndex) / ClonedSceneStride) + 1;
                    float baseWalkY = proto.WalkColBasePos.y;
                    float targetWalkY = baseWalkY < 50f
                        ? 400f
                        : (baseWalkY <= 450f ? baseWalkY + 200f : Math.Min(baseWalkY, 650f));
                    Vector3 walkPos = new Vector3(
                        proto.WalkColBasePos.x + slotOrdinal * 150f,
                        targetWalkY,
                        proto.WalkColBasePos.z + slotOrdinal * 150f);
                    clonedWalkColObj.name = proto.WalkCol.name + "_CoopClone_" + cloneSceneIndex;
                    clonedWalkColObj.transform.SetPositionAndRotation(walkPos, proto.WalkColBaseRot);
                    clonedWalkCol = clonedWalkColObj.transform;
                }

                // Parent Anchor inside 2-level dummy under clonedBody so Anchor.Awake() reparents cleanly.
                if (clonedAnchorObj != null && clonedHullRb != null)
                {
                    anchorDummyParent = new GameObject("CoopAnchorParent");
                    anchorDummyParent.transform.SetParent(clonedBody.transform, false);
                    clonedAnchorObj.name = proto.AnchorObj.name + "_CoopClone_" + cloneSceneIndex;
                    clonedAnchorObj.transform.SetParent(anchorDummyParent.transform, false);

                    Anchor clonedAnchor = clonedAnchorObj.GetComponent<Anchor>();
                    ConfigurableJoint clonedJoint = clonedAnchorObj.GetComponent<ConfigurableJoint>();
                    if (clonedJoint != null)
                        clonedJoint.connectedBody = clonedHullRb;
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
                    }
                    clonedAnchorObj.SetActive(true);
                }

                // Reapply non-serialized physics and BoatLocalItems baselines before activation.
                if (proto.BaseMass > 0f && clonedHullRb != null)
                    clonedHullRb.mass = proto.BaseMass;
                Crest.BoatProbes clonedProbes = clonedBody.GetComponent<Crest.BoatProbes>();
                if (clonedProbes != null)
                {
                    if (proto.ProbesAlreadyScaled && _boatProbesCustomScale != null)
                        _boatProbesCustomScale.SetValue(clonedProbes, Vector3.one);
                    if (proto.BaseBuoyancy > 0f)
                        clonedProbes._forceMultiplier = proto.BaseBuoyancy;
                }
                BoatDamage clonedDamage = clonedBody.GetComponent<BoatDamage>();
                if (clonedDamage != null)
                {
                    clonedDamage.waterLevel = 0f;
                    clonedDamage.hullDamage = 0f;
                    clonedDamage.oakum = 1f;
                    clonedDamage.sunk = false;
                }
                BoatLocalItems clonedLocalItems = clonedBody.GetComponent<BoatLocalItems>();
                if (clonedLocalItems != null)
                {
                    if (_localItemsCachedItems != null) _localItemsCachedItems.SetValue(clonedLocalItems, null);
                    if (_localItemsLoaded != null) _localItemsLoaded.SetValue(clonedLocalItems, true);
                    if (_localItemsFixedFrames != null) _localItemsFixedFrames.SetValue(clonedLocalItems, 10);
                    if (_localItemsBoatIndex != null) _localItemsBoatIndex.SetValue(clonedLocalItems, cloneSceneIndex);
                }

                if (clonedWalkCol != null)
                {
                    clonedWalkCol.SetParent(walkColParent, true);
                    clonedWalkColObj.SetActive(true);
                }

                BoatHorizon clonedHorizon = clonedBody.GetComponentInChildren<BoatHorizon>(true);
                clonedBody.SetActive(false);
                clonedBody.transform.SetParent(shiftingWorld, true);
                clonedBody.SetActive(true);

                if (clonedAnchorObj != null && clonedAnchorObj.transform.parent != shiftingWorld)
                    clonedAnchorObj.transform.SetParent(shiftingWorld, true);
                if (anchorDummyParent != null)
                    UnityEngine.Object.Destroy(anchorDummyParent);

                if (clonedHorizon != null)
                    RegisterHorizonInSwitcher(clonedHorizon);

                PurchasableBoat clonedPurchasable = clonedBody.GetComponent<PurchasableBoat>();
                if (clonedPurchasable != null)
                {
                    try
                    {
                        GameObject ui = _purchaseBoatUi?.GetValue(clonedPurchasable) as GameObject;
                        if (ui != null) ui.SetActive(false);
                    }
                    catch { }
                }
                clonedSaveable.extraSetting = true;

                var entry = new CloneEntry
                {
                    SceneIndex = cloneSceneIndex,
                    PrefabIndex = proto.PrefabIndex,
                    AppliedGeneration = 0u,
                    FromPristinePrototype = true,
                    Body = clonedBody,
                    WalkCol = clonedWalkColObj,
                    AnchorObj = clonedAnchorObj,
                    Horizon = clonedHorizon,
                };
                entry.RegisteredIndices.AddRange(registeredIndices);
                _clones[cloneSceneIndex] = entry;

                Plugin.Logger?.LogInfo("[BoatClone] Created dynamic boat sceneIndex=" + cloneSceneIndex +
                    " from pristine prototype=" + proto.PrefabIndex +
                    " registered=" + string.Join(",", registeredIndices));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogError("[BoatClone] Failed to clone prototype=" + proto.PrefabIndex +
                    " into sceneIndex=" + cloneSceneIndex + ": " + ex);
                if (clonedAnchorObj != null) UnityEngine.Object.Destroy(clonedAnchorObj);
                if (clonedWalkColObj != null) UnityEngine.Object.Destroy(clonedWalkColObj);
                if (clonedBody != null) UnityEngine.Object.Destroy(clonedBody);
                return false;
            }
            finally
            {
                if (clonedContainer != null) UnityEngine.Object.Destroy(clonedContainer);
                if (staging != null) UnityEngine.Object.Destroy(staging);
            }
        }

        private static void AssignRemainingChildSaveableIndices(
            GameObject clonedBody,
            SaveableObject clonedSaveable,
            int cloneSceneIndex,
            List<int> registeredIndices)
        {
            SaveableObject[] childSaveables = clonedBody.GetComponentsInChildren<SaveableObject>(true);
            if (childSaveables == null) return;
            int nextSubSlot = 1;
            for (int i = 0; i < childSaveables.Length; i++)
            {
                SaveableObject childSo = childSaveables[i];
                if (childSo == null || childSo == clonedSaveable)
                    continue;
                if (registeredIndices.Contains(childSo.sceneIndex))
                    continue;
                while (nextSubSlot < AnchorSlotOffset && registeredIndices.Contains(cloneSceneIndex + nextSubSlot))
                    nextSubSlot++;

                int assignedIdx;
                if (nextSubSlot < AnchorSlotOffset)
                {
                    assignedIdx = cloneSceneIndex + nextSubSlot;
                    nextSubSlot++;
                }
                else
                {
                    assignedIdx = _nextOverflowChildSlot++;
                    EnsureRegistryCapacity(assignedIdx + 16);
                }

                childSo.sceneIndex = assignedIdx;
                childSo.extraSetting = false;
                ResetSaveableFlags(childSo);
                registeredIndices.Add(assignedIdx);
            }
        }

        private static bool CloneTemplateCore(
            int cloneSceneIndex,
            int templatePrefabIndex,
            SaveableObject templateSaveable,
            Vector3 realPos,
            Quaternion rotation,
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
                // Place the hull before creating its anchor or enabling its colliders.
                clonedBody.transform.SetPositionAndRotation(CoordSpace.RealToLocal(realPos), rotation);
                // Sibling indices still match here, before copied cargo and sails are removed.
                var bodyTransformMap = new Dictionary<Transform, Transform>();
                MapHierarchyRecursive(templateBody.transform, clonedBody.transform, bodyTransformMap);

                // Strip any loose cargo/item SaveablePrefabs copied from the template hull.
                SaveablePrefab[] copiedItems = clonedBody.GetComponentsInChildren<SaveablePrefab>(true);
                if (copiedItems != null)
                {
                    for (int i = 0; i < copiedItems.Length; i++)
                    {
                        if (copiedItems[i] != null && copiedItems[i].gameObject != clonedBody)
                            UnityEngine.Object.DestroyImmediate(copiedItems[i].gameObject);
                    }
                }
                int strippedRuntime = StripRuntimeOnlyObjects(clonedBody.transform);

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
                    // Keep the cargo physics deck above sea level (avoiding Crest buoyancy), above
                    // vanilla decks, and below ShipyardSailColChecker's 900 m ceiling across all slots.
                    float baseWalkY = templateWalkCol.position.y;
                    float targetWalkY = baseWalkY < 50f
                        ? 400f
                        : (baseWalkY <= 450f ? baseWalkY + 200f : Math.Min(baseWalkY, 650f));
                    Vector3 walkPos = new Vector3(
                        templateWalkCol.position.x + slotOrdinal * 150f,
                        targetWalkY,
                        templateWalkCol.position.z + slotOrdinal * 150f);

                    clonedWalkColObj = UnityEngine.Object.Instantiate(templateWalkCol.gameObject, staging.transform);
                    clonedWalkColObj.name = templateWalkCol.name + "_CoopClone_" + cloneSceneIndex;
                    clonedWalkColObj.transform.SetPositionAndRotation(walkPos, templateWalkCol.rotation);
                    clonedWalkCol = clonedWalkColObj.transform;

                    // Map before stripping runtime children so sibling indices still match templateWalkCol.
                    var walkMap = new Dictionary<Transform, Transform>();
                    MapHierarchyRecursive(templateWalkCol, clonedWalkCol, walkMap);
                    // The template deck also carries live item proxies, sail col checkers, and when
                    // the local player stands on the template, the player's controller. Copies would
                    // drive the template's items and overwrite Refs.charController / Refs.observerMirror on Awake.
                    strippedRuntime += StripRuntimeOnlyObjects(clonedWalkCol);
                    clonedRefs.walkCol = clonedWalkCol;

                    BoatEmbarkCollider[] embarkCols = clonedBody.GetComponentsInChildren<BoatEmbarkCollider>(true);
                    if (embarkCols != null)
                    {
                        for (int i = 0; i < embarkCols.Length; i++)
                        {
                            BoatEmbarkCollider ec = embarkCols[i];
                            if (ec != null && ec.walkCollider != null &&
                                walkMap.TryGetValue(ec.walkCollider, out Transform mapped) && mapped != null)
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
                                walkMap.TryGetValue(po.walkColObject.transform, out Transform mappedWalkObj) && mappedWalkObj != null)
                            {
                                po.walkColObject = mappedWalkObj.gameObject;
                            }
                        }
                    }

                    Mast[] clonedMasts = clonedBody.GetComponentsInChildren<Mast>(true);
                    HashSet<Transform> protectedHullAtts = CollectMastAttachments(clonedMasts);
                    Rigidbody clonedRb = clonedBody.GetComponent<Rigidbody>();
                    if (clonedMasts != null)
                    {
                        for (int i = 0; i < clonedMasts.Length; i++)
                        {
                            Mast m = clonedMasts[i];
                            if (m == null) continue;
                            m.shipRigidbody = clonedRb;
                            if (m.walkColMast != null &&
                                walkMap.TryGetValue(m.walkColMast, out Transform mappedMast) && mappedMast != null)
                                m.walkColMast = mappedMast;
                            DestroyCopiedSails(m, clonedBody.transform, protectedHullAtts);
                            if (suppressDefaultSails)
                            {
                                m.startSailPrefab = null;
                                m.startSailPrefabs = Array.Empty<GameObject>();
                            }
                        }
                    }

                    // Clear pre-copied template Mast references so BoatRefs.RegisterMast populates fresh array on Awake.
                    clonedRefs.masts = Array.Empty<Mast>();
                    StripOrphanedSailControllers(clonedBody.transform, protectedHullAtts);
                }
                else
                {
                    Mast[] clonedMasts = clonedBody.GetComponentsInChildren<Mast>(true);
                    HashSet<Transform> protectedHullAtts = CollectMastAttachments(clonedMasts);
                    if (clonedMasts != null)
                    {
                        for (int i = 0; i < clonedMasts.Length; i++)
                        {
                            Mast m = clonedMasts[i];
                            if (m == null) continue;
                            DestroyCopiedSails(m, clonedBody.transform, protectedHullAtts);
                            if (suppressDefaultSails)
                            {
                                m.startSailPrefab = null;
                                m.startSailPrefabs = Array.Empty<GameObject>();
                            }
                        }
                    }
                    if (clonedRefs != null)
                        clonedRefs.masts = Array.Empty<Mast>();
                    StripOrphanedSailControllers(clonedBody.transform, protectedHullAtts);
                }

                // 3. Reset MooringSet & PickupableBoatMooringRopes cleanly to coil poses (template might be moored!).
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
                                MapHierarchyRecursive(ropeSo.transform, dupRopeObj.transform, bodyTransformMap);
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

                // 3b. Ensure any remaining child SaveableObjects under clonedBody get distinct indices.
                AssignRemainingChildSaveableIndices(clonedBody, clonedSaveable, cloneSceneIndex, registeredIndices);

                // 4. Clone Anchor into dummy 2-level child under clonedBody so Anchor.Awake() reparents to shiftingWorld.
                Rigidbody clonedBodyRbForAnchor = clonedBody.GetComponent<Rigidbody>();
                if (templateAnchor != null && clonedBodyRbForAnchor != null)
                {
                    anchorDummyParent = new GameObject("CoopAnchorParent");
                    anchorDummyParent.transform.SetParent(clonedBody.transform, false);

                    clonedAnchorObj = UnityEngine.Object.Instantiate(templateAnchor.gameObject, anchorDummyParent.transform);
                    clonedAnchorObj.name = templateAnchor.name + "_CoopClone_" + cloneSceneIndex;
                    MapHierarchyRecursive(templateAnchor.transform, clonedAnchorObj.transform, bodyTransformMap);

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
                                if (origRope != null && bodyTransformMap.TryGetValue(origRope.transform, out Transform mappedAnchorTransform))
                                {
                                    RopeEffect mappedRe = mappedAnchorTransform.GetComponent<RopeEffect>();
                                    if (mappedRe != null)
                                        _anchorControllerRopeEffect.SetValue(rca, mappedRe);
                                }
                            }
                        }
                    }

                    // Set activeSelf = true while clonedBody is still inside inactive staging so Awake fires cleanly upon activation.
                    clonedAnchorObj.SetActive(true);
                }

                // The hull, detached shrouds and anchor are instantiated separately. Unity
                // keeps their cross-object rope references pointing at the template.
                foreach (var effect in clonedBody.GetComponentsInChildren<RopeEffect>(true))
                    if (effect.attachment != null && bodyTransformMap.TryGetValue(effect.attachment, out Transform attachment)
                        && attachment != null)
                        effect.attachment = attachment;
                // Also strip any ClothRope or cakeslice.Outline copied inside separately instantiated ropes or anchors.
                foreach (var cloth in clonedBody.GetComponentsInChildren<ClothRope>(true))
                    if (cloth != null && cloth.gameObject != clonedBody)
                        UnityEngine.Object.DestroyImmediate(cloth.gameObject);
                foreach (var outline in clonedBody.GetComponentsInChildren<cakeslice.Outline>(true))
                    if (outline != null)
                        UnityEngine.Object.DestroyImmediate(outline);

                // Restore bare hull mass before BoatMass.Awake() captures selfMass = body.mass,
                // because a live template's Rigidbody.mass includes its cargo, parts and embarked player.
                BoatMass templateMass = templateBody.GetComponent<BoatMass>();
                Rigidbody clonedHullRb = clonedBody.GetComponent<Rigidbody>();
                if (templateMass != null && clonedHullRb != null && _boatMassSelfMass != null)
                {
                    object rawMass = _boatMassSelfMass.GetValue(templateMass);
                    if (rawMass is float baseMass && baseMass > 0f)
                        clonedHullRb.mass = baseMass;
                }

                // Crest.BoatProbes.Start() multiplies _forcePoints by customScale and allocates
                // appliedBuoyancyForces. If the template already ran Start(), its copied _forcePoints
                // are already scaled; reset customScale to Vector3.one so Start() does not shrink
                // the buoyancy footprint a second time.
                Crest.BoatProbes templateProbes = templateBody.GetComponent<Crest.BoatProbes>();
                Crest.BoatProbes clonedProbes = clonedBody.GetComponent<Crest.BoatProbes>();
                if (templateProbes != null && clonedProbes != null)
                {
                    if (_boatProbesCustomScale != null &&
                        templateProbes.appliedBuoyancyForces != null &&
                        templateProbes.appliedBuoyancyForces.Length > 0)
                    {
                        _boatProbesCustomScale.SetValue(clonedProbes, Vector3.one);
                    }
                    BoatDamage templateDamage = templateBody.GetComponent<BoatDamage>();
                    if (templateDamage != null && _boatDamageBaseBuoyancy != null)
                    {
                        object rawBuoy = _boatDamageBaseBuoyancy.GetValue(templateDamage);
                        if (rawBuoy is float baseBuoy && baseBuoy > 0f)
                            clonedProbes._forceMultiplier = baseBuoy;
                    }
                }
                BoatDamage clonedDamage = clonedBody.GetComponent<BoatDamage>();
                if (clonedDamage != null)
                {
                    clonedDamage.waterLevel = 0f;
                    clonedDamage.hullDamage = 0f;
                    clonedDamage.oakum = 1f;
                    clonedDamage.sunk = false;
                }

                // BoatImpactSounds.Awake() adds a BoatImpactSoundsCollider at runtime; remove any
                // copied component from the template (whose private sounds reference is null).
                BoatImpactSoundsCollider[] copiedImpactCols = clonedBody.GetComponents<BoatImpactSoundsCollider>();
                if (copiedImpactCols != null)
                {
                    for (int i = 0; i < copiedImpactCols.Length; i++)
                        if (copiedImpactCols[i] != null)
                            UnityEngine.Object.DestroyImmediate(copiedImpactCols[i]);
                }

                // 5. Mark BoatLocalItems already loaded so SafeToEnableBoatPhysics() passes immediately.
                // Leaving itemsLoaded=false with an empty list lets ItemSync prune cachedItems to null,
                // which deadlocks fixedFramesAfterSpawning at 0 and freezes the hull kinematic forever.
                BoatLocalItems clonedLocalItems = clonedBody.GetComponent<BoatLocalItems>();
                if (clonedLocalItems != null)
                {
                    if (_localItemsCachedItems != null)
                        _localItemsCachedItems.SetValue(clonedLocalItems, null);
                    if (_localItemsLoaded != null)
                        _localItemsLoaded.SetValue(clonedLocalItems, true);
                    if (_localItemsFixedFrames != null)
                        _localItemsFixedFrames.SetValue(clonedLocalItems, 10);
                    if (_localItemsBoatIndex != null)
                        _localItemsBoatIndex.SetValue(clonedLocalItems, cloneSceneIndex);
                }

                // 6. Reparent cleanly into world hierarchy and wake Awake() on walkCol -> Body (and child Anchor).
                if (clonedWalkCol != null)
                {
                    clonedWalkCol.SetParent(walkColParent, true);
                    clonedWalkColObj.SetActive(true);
                }

                BoatHorizon clonedHorizon = clonedBody.GetComponentInChildren<BoatHorizon>(true);
                if (clonedHorizon != null && clonedHorizon.sails != null)
                {
                    // Awake reads all joints except the trailing slot before registering BoatLocalItems.
                    // Live templates can still reference joints removed with their copied sails.
                    var joints = clonedHorizon.sails;
                    var retained = new List<HingeJoint>(joints.Length);
                    for (int i = 0; i < joints.Length - 1; i++)
                        if (joints[i] != null && joints[i].transform.IsChildOf(clonedBody.transform))
                            retained.Add(joints[i]);
                    if (joints.Length > 0)
                    {
                        HingeJoint last = joints[joints.Length - 1];
                        retained.Add(last != null && last.transform.IsChildOf(clonedBody.transform) ? last : null);
                    }
                    clonedHorizon.sails = retained.ToArray();
                }
                clonedBody.SetActive(false);
                clonedBody.transform.SetParent(shiftingWorld, true);
                clonedBody.SetActive(true);

                if (clonedAnchorObj != null && clonedAnchorObj.transform.parent != shiftingWorld)
                    clonedAnchorObj.transform.SetParent(shiftingWorld, true);
                if (anchorDummyParent != null)
                    UnityEngine.Object.Destroy(anchorDummyParent);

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
                }
                clonedSaveable.extraSetting = true;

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
                    " registered=" + string.Join(",", registeredIndices) +
                    " strippedRuntime=" + strippedRuntime);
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

        private static HashSet<Transform> CollectMastAttachments(Mast[] masts)
        {
            var set = new HashSet<Transform>();
            if (masts == null) return set;
            for (int i = 0; i < masts.Length; i++)
            {
                Mast m = masts[i];
                if (m == null) continue;
                if (m.midRopeAtt != null)
                    for (int j = 0; j < m.midRopeAtt.Length; j++)
                        if (m.midRopeAtt[j] != null) set.Add(m.midRopeAtt[j]);
                if (m.mastReefAtt != null)
                    for (int j = 0; j < m.mastReefAtt.Length; j++)
                        if (m.mastReefAtt[j] != null) set.Add(m.mastReefAtt[j]);
                if (m.mastReefAttExtension != null)
                    for (int j = 0; j < m.mastReefAttExtension.Length; j++)
                        if (m.mastReefAttExtension[j] != null) set.Add(m.mastReefAttExtension[j]);
            }
            return set;
        }

        private static void DestroyChildIfUnderRoot(Component comp, Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (comp == null) return;
            GameObject go = comp.gameObject;
            if (go == null) return;
            if (protectedTransforms != null && protectedTransforms.Contains(go.transform)) return;
            if (cloneRoot == null || (go.transform != cloneRoot && go.transform.IsChildOf(cloneRoot)))
                UnityEngine.Object.DestroyImmediate(go);
        }

        private static void DestroySailAndSatellites(GameObject sail, Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (sail == null) return;
            SailConnections sc = sail.GetComponent<SailConnections>();
            if (sc != null)
            {
                // Mast.AttachSailToMast and GPButtonRopeWinch.AttachToController reparent these
                // controllers and rope attachments out of the sail onto winches/mast/walkCol.
                DestroyChildIfUnderRoot(sc.colChecker, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.reefController, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.angleControllerMid, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.angleControllerLeft, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.angleControllerRight, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.midRopeAttachment, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.mastReefAttachment, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.mastReefAttExtension, cloneRoot, protectedTransforms);
            }
            if (protectedTransforms != null && protectedTransforms.Contains(sail.transform)) return;
            if (cloneRoot == null || (sail.transform != cloneRoot && sail.transform.IsChildOf(cloneRoot)))
                UnityEngine.Object.DestroyImmediate(sail);
        }

        private static void DestroyCopiedSails(Mast mast, Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (mast == null) return;
            if (mast.sails != null)
            {
                for (int i = 0; i < mast.sails.Count; i++)
                {
                    GameObject sail = mast.sails[i];
                    if (sail != null)
                        DestroySailAndSatellites(sail, cloneRoot, protectedTransforms);
                }
                mast.sails.Clear();
            }
            if (_mastDetachAllRopes != null)
            {
                try { _mastDetachAllRopes.Invoke(mast, null); } catch { }
            }
        }

        private static bool IsActiveRelativeToRoot(Transform t, Transform root)
        {
            while (t != null)
            {
                if (!t.gameObject.activeSelf) return false;
                if (t == root) return true;
                t = t.parent;
            }
            return true;
        }

        private static void StripOrphanedSailControllers(Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (cloneRoot == null) return;
            // Only strip active runtime sails/controllers; leave inactive baked-in hull remnants
            // (such as dhow's legacy SAIL_dhow_lateen & inactive rope controllers) intact so hull
            // attachments (e.g. Mast.midRopeAtt) and ControlsSync layouts match the vanilla template.
            SailConnections[] strayConnections = cloneRoot.GetComponentsInChildren<SailConnections>(true);
            if (strayConnections != null)
            {
                for (int i = 0; i < strayConnections.Length; i++)
                {
                    if (strayConnections[i] != null && IsActiveRelativeToRoot(strayConnections[i].transform, cloneRoot))
                        DestroySailAndSatellites(strayConnections[i].gameObject, cloneRoot, protectedTransforms);
                }
            }

            var doomed = new List<GameObject>();
            foreach (RopeControllerSailAngle c in cloneRoot.GetComponentsInChildren<RopeControllerSailAngle>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerSailAngleJib c in cloneRoot.GetComponentsInChildren<RopeControllerSailAngleJib>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerSailAngleSquare c in cloneRoot.GetComponentsInChildren<RopeControllerSailAngleSquare>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerSailReef c in cloneRoot.GetComponentsInChildren<RopeControllerSailReef>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerMirror c in cloneRoot.GetComponentsInChildren<RopeControllerMirror>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (ShipyardSailColChecker c in cloneRoot.GetComponentsInChildren<ShipyardSailColChecker>(true))
                if (c != null) doomed.Add(c.gameObject);

            for (int i = 0; i < doomed.Count; i++)
            {
                GameObject go = doomed[i];
                if (go != null && go.transform != cloneRoot &&
                    (protectedTransforms == null || !protectedTransforms.Contains(go.transform)))
                    UnityEngine.Object.DestroyImmediate(go);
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
            _localItemsFixedFrames = typeof(BoatLocalItems).GetField("fixedFramesAfterSpawning", flags);
            _localItemsBoatIndex = typeof(BoatLocalItems).GetField("boatIndex", flags);
            _boatMassSelfMass = typeof(BoatMass).GetField("selfMass", flags);
            _boatProbesCustomScale = typeof(Crest.BoatProbes).GetField("customScale", flags);
            _boatDamageBaseBuoyancy = typeof(BoatDamage).GetField("baseBuoyancy", flags);
            _purchaseBoatUi = typeof(PurchasableBoat).GetField("purchaseUI", flags);
            _embCurrentBoat = typeof(PlayerEmbarkerNew).GetField("currentBoat", flags);
            _embCurrentSmallCol = typeof(PlayerEmbarkerNew).GetField("currentSmallCol", flags);
            _embEmbarked = typeof(PlayerEmbarkerNew).GetField("embarked", flags);
            _embFrameDelay = typeof(PlayerEmbarkerNew).GetField("frameDelay", flags);
            _embPlayerDisembark = typeof(PlayerEmbarkerNew).GetMethod("PlayerDisembark", flags);
            _shipItemExitBoat = typeof(ShipItem).GetMethod("ExitBoat", flags);
            _mastDetachAllRopes = typeof(Mast).GetMethod("DetachAllRopes", flags);
        }
    }
}

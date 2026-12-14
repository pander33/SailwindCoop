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
    internal static partial class DynamicBoatCloneManager
    {
        public const int FirstClonedSceneIndex = BoatClonePolicy.FirstClonedSceneIndex;
        public const int ClonedSceneStride = BoatClonePolicy.ClonedSceneStride;
        private const int AnchorSlotOffset = BoatClonePolicy.AnchorSlotOffset;
        private const int OverflowChildSlotStart = BoatClonePolicy.OverflowChildSlotStart;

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

        public static bool IsClonedSceneIndex(int sceneIndex) => BoatClonePolicy.IsClonedSceneIndex(sceneIndex);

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

    }
}

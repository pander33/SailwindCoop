using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Dynamically instantiates isolated hull clones at scene indices &gt;= 10000 (stride 10)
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
            public Guid VesselId;
            public bool Matches(int prefab, Guid vessel) => PrefabIndex == prefab && VesselId == vessel;
            public uint AppliedGeneration;
            public bool FromPristinePrototype;
            public GameObject Body;
            public GameObject WalkCol;
            public GameObject AnchorObj;
            public BoatHorizon Horizon;
            public Dictionary<int, SaveableObject> Registered;
        }

        // A manifest can arrive before creation, or the registry can change during reload.
        // Never expose an unrelated local hull as the network vessel in that window.
        private static readonly HashSet<int> ExpectedClones = new HashSet<int>();
        private static readonly HashSet<int> ReportedConflicts = new HashSet<int>();
        internal static void ExpectClone(int slot, bool expected)
        {
            if (slot < BoatSlots.LegacyStart) return;
            if (expected ? ExpectedClones.Add(slot) : ExpectedClones.Remove(slot))
                BoatLocator.Invalidate();
            if (!expected) ReportedConflicts.Remove(slot);
        }

        internal static bool OwnsRoot(int slot, SaveableObject so) =>
            !ReferenceEquals(so, null) && _clones.TryGetValue(slot, out var clone) &&
            clone.Registered.TryGetValue(slot, out var root) && ReferenceEquals(root, so);

        internal static bool IsForeignRoot(int slot, SaveableObject so) =>
            ExpectedClones.Contains(slot) && !OwnsRoot(slot, so);

        internal static bool MatchesVesselRoot(VesselManifestDto vessel, SaveableObject root) =>
            BoatSlots.IsClone(vessel.BoatIndex, vessel.PrefabIndex)
                ? OwnsRoot(vessel.BoatIndex, root) && _clones[vessel.BoatIndex].Matches(vessel.PrefabIndex, vessel.VesselId)
                : !IsExpectedClone(vessel.BoatIndex) && !OwnsRoot(vessel.BoatIndex, root);

        internal static bool IsExpectedClone(int slot) => ExpectedClones.Contains(slot);

        internal static bool IsLoadedTemplate(int slot, int prefab, Transform hull)
        {
            if (!_clones.TryGetValue(slot, out var clone) || clone.PrefabIndex != prefab ||
                clone.Body == null) return false;
            var root = RegisteredObject(slot);
            return root != null && OwnsRoot(slot, root) && hull.IsChildOf(root.transform);
        }

        // SaveLoadManager.GetObject indexes the native array without checking its length.
        internal static SaveableObject RegisteredObject(int slot)
        {
            var objects = SaveLoadManager.instance?.GetCurrentObjects();
            return objects != null && slot >= 0 && slot < objects.Length ? objects[slot] : null;
        }

        private static readonly Dictionary<int, CloneEntry> _clones = new Dictionary<int, CloneEntry>();
        private static readonly BoatPrototypePool _prototypePool = new BoatPrototypePool();
        // Only a berth conflict expires when its occupying hull moves. Storage needs an explicit restore.
        private static readonly Dictionary<ushort, bool> _conflictHiddenStarters = new Dictionary<ushort, bool>();
        private static readonly ushort[] StarterIndices = { 10, 40, 90 };
        private static readonly Dictionary<ushort, bool> _hiddenStoredVanillaBoats = new Dictionary<ushort, bool>();
        private static readonly HashSet<ushort> _pendingHomeMoorings = new HashSet<ushort>();
        private static float _berthCheckElapsed;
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
        private static FieldInfo _trapdoorWalkCol;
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

        public static bool IsClonedSceneIndex(int sceneIndex)
        {
            if (BoatClonePolicy.IsClonedSceneIndex(sceneIndex)) return true;
            if (sceneIndex < BoatSlots.LegacyStart) return false;
            // A pre-154 clone may still occupy a block in the new native range.
            if (_clones.ContainsKey(sceneIndex)) return true;
            foreach (var pair in _clones)
                if (pair.Key < FirstClonedSceneIndex && pair.Value.Registered.ContainsKey(sceneIndex))
                    return true;
            return false;
        }

        public static int GetRegisteredCount() => _clones.Count;

        public static int GetPrototypeCount() => _prototypePool.PrototypeCount;

        public static void ClearStockRigs()
        {
            ReportedConflicts.Clear();
            _pendingHomeMoorings.Clear();
            _berthCheckElapsed = 0f;
            _prototypePool.Clear();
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

        public static void RestoreAllHiddenStoredVanillaVessels(bool returningToSolo = false)
        {
            _pendingHomeMoorings.Clear();
            _berthCheckElapsed = 0f;
            if (_hiddenStoredVanillaBoats.Count == 0 && _conflictHiddenStarters.Count == 0)
                return;
            SaveLoadManager slm = SaveLoadManager.instance;
            var hidden = new List<KeyValuePair<ushort, bool>>(_hiddenStoredVanillaBoats);
            hidden.AddRange(_conflictHiddenStarters);
            _hiddenStoredVanillaBoats.Clear();
            _conflictHiddenStarters.Clear();
            if (slm != null)
            {
                for (int i = 0; i < hidden.Count; i++)
                {
                    var kv = hidden[i];
                    SaveableObject so = RegisteredObject(kv.Key);
                    if (so != null)
                    {
                        SetHorizonManaged(so, true);
                        bool activated = !so.gameObject.activeSelf;
                        if (activated)
                            so.gameObject.SetActive(true);
                        Rigidbody rb = so.GetComponent<Rigidbody>();
                        if (rb != null)
                            rb.isKinematic = kv.Value;
                        // Storage explicitly unmoors the hull. A rebind alone cannot
                        // recover those lines when play continues in this same scene.
                        if (returningToSolo && !so.extraSetting && GameState.playing &&
                            !GameState.currentlyLoading && CoordSpace.Ready &&
                            !BoatCloneMooringAnchorBinder.IsSecured(so) && !HasLiveBerthConflict(kv.Key, so))
                        {
                            RestoreVanillaToHomeBerthAndMoor(kv.Key, so);
                            _pendingHomeMoorings.Remove(kv.Key);
                        }
                        else if (activated) MooringSpringRebinder.RebindForBody(rb);
                        if (!so.extraSetting)
                            ShipyardSync.SetPurchaseUiVisible(so.GetComponent<PurchasableBoat>(), true);
                    }
                }
            }
        }

        internal static bool TryGetVanillaHomePose(int sceneIndex, out VanillaHomePose pose)
            => _prototypePool.TryGetVanillaHomePose(sceneIndex, out pose);

        private static bool TryResolveVanillaHomeRealPos(ushort sceneIdx, SaveableObject so, out Vector3 homeRealPos)
        {
            if (_prototypePool.TryGetVanillaHomePose(sceneIdx, out VanillaHomePose home))
            {
                homeRealPos = home.RealPos;
                return true;
            }
            if (!ReferenceEquals(so, null))
                return TryResolveLiveSaveableRealPos(so, out homeRealPos);
            homeRealPos = Vector3.zero;
            return false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static bool TryResolveLiveSaveableRealPos(SaveableObject so, out Vector3 realPos)
        {
            if (so != null && CoordSpace.Ready)
            {
                realPos = CoordSpace.LocalToReal(so.transform.position);
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        private static bool TakeHiddenVanillaState(ushort boatIndex, out bool prevKinematic)
        {
            if (_hiddenStoredVanillaBoats.TryGetValue(boatIndex, out prevKinematic))
                return _hiddenStoredVanillaBoats.Remove(boatIndex);
            return _conflictHiddenStarters.TryGetValue(boatIndex, out prevKinematic) &&
                   _conflictHiddenStarters.Remove(boatIndex);
        }

        private static bool UnhideStoredVanillaVessel(ushort boatIndex, SaveableObject so, bool restoreToHomeBerth = false)
        {
            if (!restoreToHomeBerth) _pendingHomeMoorings.Remove(boatIndex);
            if (so == null) return false;
            bool wasTracked = TakeHiddenVanillaState(boatIndex, out bool prevKinematic);
            bool activated = !so.gameObject.activeSelf;
            if (activated) so.gameObject.SetActive(true);
            Rigidbody rb = wasTracked || activated ? so.GetComponent<Rigidbody>() : null;
            if (wasTracked)
            {
                SetHorizonManaged(so, true);
                if (rb != null)
                    rb.isKinematic = prevKinematic;
            }
            if (wasTracked && restoreToHomeBerth)
            {
                MooringSync.ReleaseIncomingMoorings(boatIndex, so.transform);
                BoatCloneMooringAnchorBinder.UnmoorAndResetAnchor(boatIndex, so);
                ReefAllSails(so);
                RestoreVanillaToHomeBerthAndMoor(boatIndex, so);
                ShowroomBoatGuard.EnsureHeldIfShowroom(Runtime.CoopBehaviour.Instance, so.transform, rb);
            }
            else if (activated)
                MooringSpringRebinder.RebindForBody(rb);
            return wasTracked || activated;
        }

        private static HashSet<ushort> VanillaBerthCandidates()
        {
            // Keep the original three as a fallback for scenes loaded before capture was ready.
            var slots = new HashSet<ushort>(StarterIndices);
            foreach (int slot in _prototypePool.VanillaHomeSlots)
                if (slot < FirstClonedSceneIndex) slots.Add((ushort)slot);
            slots.UnionWith(_conflictHiddenStarters.Keys);
            slots.RemoveWhere(slot => IsClonedSceneIndex(slot) || IsExpectedClone(slot));
            return slots;
        }

        private static bool BerthSceneReady()
            => SaveLoadManager.instance != null && GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready;

        internal static void HideConflictingUnownedVanillaStarterNear(Vector3 realPos, ushort excludeBoatIndex = 0)
        {
            if (!BerthSceneReady()) return;
            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;
            foreach (ushort sceneIdx in VanillaBerthCandidates())
            {
                if (sceneIdx == excludeBoatIndex || IsHiddenStoredVanillaBoat(sceneIdx) ||
                    coopInst?.Dedicated?.Bubbles?.TryGetKnownVesselState(sceneIdx, out _) == true)
                    continue;
                SaveableObject so = RegisteredObject(sceneIdx);
                if (so == null || so.extraSetting)
                    continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb == null || pb.isHouse)
                    continue;
                if (!TryResolveVanillaHomeRealPos(sceneIdx, so, out Vector3 vanillaReal))
                    continue;
                float dx = realPos.x - vanillaReal.x;
                float dz = realPos.z - vanillaReal.z;
                // Only hide when occupying the same pier berth (< 7m); Neverdin Berth 0 & 1 are 8.1m apart across the pier.
                if (SameStarterBerth(dx, dz))
                    HideForBerthConflict(sceneIdx, so, pb, shipyard);
            }
        }

        private static bool SameStarterBerth(float dx, float dz) => dx * dx + dz * dz < 7f * 7f;
        private static bool WithinDepartureClearance(float dx, float dz) => dx * dx + dz * dz < 20f * 20f;

        private static void HideForBerthConflict(ushort index, SaveableObject so, PurchasableBoat pb, ShipyardSync shipyard, bool notifyNetwork = true)
        {
            // A remote restore or purchase can be sold again before this peer wakes the hidden body.
            // Keep its original kinematic flag without waking it in an occupied berth.
            if (!_hiddenStoredVanillaBoats.ContainsKey(index) && !_conflictHiddenStarters.ContainsKey(index))
                HideStoredVanillaVessel(index, so, pb, shipyard, notifyNetwork);
            else
            {
                _pendingHomeMoorings.Remove(index);
                BoatGenerationBook.Session.Set(index, 0u);
            }
            if (TakeHiddenVanillaState(index, out bool prevKinematic))
                _conflictHiddenStarters[index] = prevKinematic;
        }

        internal static void HideConflictingUnownedStarterVanillaVessels(IList<VesselRecord> vessels)
        {
            if (vessels == null || !BerthSceneReady()) return;
            var registeredVanilla = new HashSet<int>();
            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr != null && vr.BoatIndex > 0 && !vr.IsDynamicClone)
                    registeredVanilla.Add(vr.BoatIndex);
            }
            var coopInst = Runtime.CoopBehaviour.Instance;
            var shipyard = coopInst != null ? coopInst.Shipyard : null;
            foreach (ushort sceneIdx in VanillaBerthCandidates())
            {
                if (registeredVanilla.Contains(sceneIdx) || _hiddenStoredVanillaBoats.ContainsKey(sceneIdx))
                    continue;
                SaveableObject so = RegisteredObject(sceneIdx);
                if (so == null || so.extraSetting) continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb == null || pb.isHouse) continue;
                bool conflict = HasActiveStarterConflict(sceneIdx, so, vessels);
                if (conflict)
                    HideForBerthConflict(sceneIdx, so, pb, shipyard, notifyNetwork: false);
                else if (_conflictHiddenStarters.ContainsKey(sceneIdx) &&
                         UnhideStoredVanillaVessel(sceneIdx, so, restoreToHomeBerth: true))
                    ShipyardSync.SetPurchaseUiVisible(pb, true);
            }
        }

        private static bool BerthCheckDue(float dt)
        {
            if (_conflictHiddenStarters.Count == 0 && _pendingHomeMoorings.Count == 0)
                return false;
            _berthCheckElapsed += dt;
            if (_berthCheckElapsed < 2.5f) return false;
            _berthCheckElapsed = 0f;
            return true;
        }

        internal static void TickVanillaBerths(float dt)
        {
            if (!BerthCheckDue(dt) || !BerthSceneReady() || CoordSpace.ShiftingThisFrame) return;
            var bubbles = Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles;
            if (bubbles == null) return;
            if (_pendingHomeMoorings.Count > 0)
            {
                foreach (ushort index in new List<ushort>(_pendingHomeMoorings))
                {
                    SaveableObject so = RegisteredObject(index);
                    if (so == null || so.extraSetting || IsClonedSceneIndex(index) || IsExpectedClone(index) ||
                        IsHiddenStoredVanillaBoat(index) ||
                        bubbles.TryGetKnownVesselState(index, out _) ||
                        !TryGetVanillaHomePose(index, out var home))
                    {
                        _pendingHomeMoorings.Remove(index);
                        continue;
                    }
                    // The horizon switcher can deactivate the hull independently of storage.
                    if (!so.gameObject.activeInHierarchy || !home.IsNear(CoordSpace.LocalToReal(so.transform.position)) ||
                        HasLiveBerthConflict(index, so)) continue;
                    if (BoatCloneMooringAnchorBinder.MoorToNativeHomeBerthOrAnchor(so, retry: true))
                        _pendingHomeMoorings.Remove(index);
                }
            }
            ReevaluateConflictHiddenVanillaVesselsLive();
        }

        internal static void ReevaluateConflictHiddenVanillaVesselsLive()
        {
            if (_conflictHiddenStarters.Count == 0 || !BerthSceneReady()) return;
            var bubbles = Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles;
            var candidates = new List<ushort>(_conflictHiddenStarters.Keys);
            for (int i = 0; i < candidates.Count; i++)
            {
                ushort sceneIdx = candidates[i];
                if (IsExpectedClone(sceneIdx) || IsClonedSceneIndex(sceneIdx) ||
                    bubbles != null && bubbles.TryGetKnownVesselState(sceneIdx, out _))
                    continue;
                SaveableObject so = RegisteredObject(sceneIdx);
                if (so == null || so.extraSetting)
                    continue;
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb == null || pb.isHouse)
                    continue;
                if (!HasLiveBerthConflict(sceneIdx, so) &&
                    UnhideStoredVanillaVessel(sceneIdx, so, restoreToHomeBerth: true))
                {
                    ShipyardSync.SetPurchaseUiVisible(pb, true);
                }
            }
        }

        internal static bool IsHiddenStoredVanillaBoat(int sceneIndex)
            => sceneIndex > 0 && !IsClonedSceneIndex(sceneIndex) &&
               (_hiddenStoredVanillaBoats.ContainsKey((ushort)sceneIndex) ||
                _conflictHiddenStarters.ContainsKey((ushort)sceneIndex));

        internal static void HideStoredVanillaVessel(ushort boatIndex, SaveableObject so, PurchasableBoat pb, ShipyardSync shipyard, bool notifyNetwork = true)
        {
            if (so == null || boatIndex == 0 || IsClonedSceneIndex(boatIndex))
                return;
            _pendingHomeMoorings.Remove(boatIndex);
            bool tracked = TakeHiddenVanillaState(boatIndex, out bool originalKinematic);
            ResetVanillaVesselCore(boatIndex, so, pb, shipyard, notifyNetwork: notifyNetwork, restoreToHomeBerth: false);
            ShipyardSync.SetPurchaseUiVisible(pb, false);
            Rigidbody rb = so.GetComponent<Rigidbody>();
            // A showroom hold temporarily forces true. Keep the pre-hold flag across storage.
            var holds = VesselBodyHoldTable.Instance;
            if (!holds.TryReleaseOwner(rb, BodyHoldOwner.Showroom, out bool prevKinematic) &&
                !holds.TryGetOriginalKinematic(rb, out prevKinematic))
                prevKinematic = rb != null && rb.isKinematic;
            if (rb != null)
            {
                if (!rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
                rb.isKinematic = true;
            }
            SetHorizonManaged(so, false);
            if (so.gameObject.activeSelf)
                so.gameObject.SetActive(false);
            _hiddenStoredVanillaBoats[boatIndex] = tracked ? originalKinematic : prevKinematic;
        }

        internal static void OnVanillaVesselRegistered(ushort index)
        {
            _pendingHomeMoorings.Remove(index);
            if (GameState.playing && !GameState.currentlyLoading && !_prototypePool.HasVanillaHomePose(index))
                TryCaptureLateVanillaHome(index, RegisteredObject(index));
        }

        // A mod may register its hull after the pre-load scan. Only trust a still-unowned
        // body physically tied to its own native berth, before applying the first manifest.
        private static void TryCaptureLateVanillaHome(ushort index, SaveableObject so)
        {
            if (_prototypePool.HasVanillaHomePose(index) || IsClonedSceneIndex(index) || IsExpectedClone(index) ||
                so == null || so.sceneIndex != index || so.extraSetting || IsHiddenStoredVanillaBoat(index) ||
                !CoordSpace.Ready || CoordSpace.ShiftingThisFrame) return;
            var pb = so.GetComponent<PurchasableBoat>();
            if (pb == null || pb.isHouse || !BoatCloneMooringAnchorBinder.IsAtNativeHomeBollard(so)) return;
            _prototypePool.SetVanillaHomePose(index, CoordSpace.LocalToReal(so.transform.position), so.transform.rotation);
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
            bool coordReady = CoordSpace.Ready;
            for (int sceneIdx = 1; sceneIdx < limit; sceneIdx++)
            {
                if (objs[sceneIdx] == null || IsClonedSceneIndex(sceneIdx)) continue;
                bool haveRig = _prototypePool.HasStockRig(sceneIdx);
                bool haveProto = _prototypePool.HasValidPrototype(sceneIdx);
                bool haveHomePose = _prototypePool.HasVanillaHomePose(sceneIdx);
                if (haveRig && haveProto && haveHomePose)
                {
                    scannedBoats++;
                    continue;
                }
                SaveableObject so = objs[sceneIdx];
                PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                if (pb != null && pb.isHouse) continue;
                if (pb == null && so.GetComponent<BoatRefs>() == null) continue;
                scannedBoats++;
                if (!haveHomePose)
                {
                    if (coordReady)
                    {
                        _prototypePool.SetVanillaHomePose(sceneIdx, CoordSpace.LocalToReal(so.transform.position), so.transform.rotation);
                    }
                    else
                    {
                        anyDeferred = true;
                    }
                }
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
            => BoatCloneRigBuilder.HasPendingMastStartSails(saveable);

        public static bool EnsureClone(int cloneSceneIndex, int templatePrefabIndex, Guid vesselId, Vector3 realPos, Quaternion rot,
            bool suppressDefaultSails = false)
        {
            if (!BoatSlots.IsClone(cloneSceneIndex, templatePrefabIndex) || templatePrefabIndex <= 0)
                return false;
            if (SaveLoadManager.instance == null)
                return false;

            ExpectClone(cloneSceneIndex, true);
            EnsureReflection();
            EnsureRegistryCapacity(cloneSceneIndex + ClonedSceneStride + 4);
            var current = SaveLoadManager.instance.GetObject(cloneSceneIndex);
            if (current != null && OwnsRoot(cloneSceneIndex, current))
            {
                var loaded = _clones[cloneSceneIndex];
                if (loaded.Matches(templatePrefabIndex, vesselId) && loaded.Body != null) return true;
                // A reused slot needs a fresh hull before applying the new manifest.
                RemoveClone(cloneSceneIndex, notifyNetwork: false);
                current = RegisteredObject(cloneSceneIndex);
            }
            if (current != null)
            {
                if (ReportedConflicts.Add(cloneSceneIndex))
                    Plugin.Logger?.LogWarning("[BoatClone] Scene slot " + cloneSceneIndex +
                        " is occupied. Leaving the local object untouched and deferring this clone.");
                return false;
            }
            if (_clones.TryGetValue(cloneSceneIndex, out var existing))
            {
                if (existing.Body != null) return false; // still awaiting native registration
                _clones.Remove(cloneSceneIndex);
            }

            SaveableObject templateSaveable = FindTemplateSaveable(templatePrefabIndex);
            if (_prototypePool.TryGetPrototype(templatePrefabIndex, out HullPrototype proto))
            {
                if (templateSaveable != null)
                    EnsureStockRigCaptured(templatePrefabIndex, templateSaveable);
                return CloneFromPrototype(cloneSceneIndex, vesselId, proto, templateSaveable, realPos, rot, suppressDefaultSails);
            }

            if (templateSaveable == null)
            {
                // The ship stays in the world without a hull here, and every retry ends up here again.
                if (ReportedConflicts.Add(cloneSceneIndex))
                    Plugin.Logger?.LogWarning("[BoatClone] Ship #" + cloneSceneIndex + " is not shown: this game has no hull " +
                        templatePrefabIndex + ". Install the ship mod that the world uses.");
                return false;
            }

            EnsureStockRigCaptured(templatePrefabIndex, templateSaveable);
            return CloneTemplateCore(cloneSceneIndex, templatePrefabIndex, vesselId, templateSaveable, realPos, rot, suppressDefaultSails);
        }

        // Full official reconciliation supplies its own authoritative list. Incremental
        // prewarm/readback must not put an already newer hull back at an earlier layout.
        internal static bool HasNewerProjectedGeneration(VesselManifestDto manifest) =>
            _clones.TryGetValue(manifest.BoatIndex, out var clone) && clone.AppliedGeneration != 0 &&
            VesselManifestOrder.IsPast(manifest.VesselId, manifest.Generation, clone.VesselId, clone.AppliedGeneration);

        private static bool IsStaleRigManifest(VesselManifestDto manifest)
        {
            return HasNewerProjectedGeneration(manifest) ||
                Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.IsStaleLiveManifest(manifest) == true;
        }

        public static bool EnsureVesselFromManifest(
            VesselManifestDto manifest,
            bool forcePoseUpdate = false,
            bool forceAppearanceReconcile = false)
        {
            if (manifest == null || !manifest.IsDynamicClone || manifest.PrefabIndex <= 0 ||
                (!forceAppearanceReconcile && IsStaleRigManifest(manifest)))
                return false;

            _clones.TryGetValue(manifest.BoatIndex, out CloneEntry previous);
            if (!EnsureClone(manifest.BoatIndex, manifest.PrefabIndex, manifest.VesselId, manifest.RealPos, manifest.Rot,
                    suppressDefaultSails: manifest.HasCustomRig))
                return false;
            _clones.TryGetValue(manifest.BoatIndex, out var entry);
            bool existed = entry != null && ReferenceEquals(previous, entry) && entry.Body != null;

            SaveableObject clonedSaveable = RegisteredObject(manifest.BoatIndex);
            if (clonedSaveable == null || !OwnsRoot(manifest.BoatIndex, clonedSaveable))
                return false;
            // Purchases can first materialize during a later prewarm or cold wake-up.
            // Full reconciles already check the entire authoritative list silently.
            if (!existed && !forceAppearanceReconcile && _activeReconcileVessels == null)
                HideConflictingUnownedVanillaStarterNear(manifest.RealPos, manifest.BoatIndex);
            if (existed && !forcePoseUpdate && !forceAppearanceReconcile && ShipyardSync.Suspended(manifest.BoatIndex))
                return true;

            uint targetGen = Math.Max(1u, manifest.Generation);

            if (RigRetryAfter.TryGetValue(manifest.BoatIndex, out var retryAt) && Time.unscaledTime < retryAt) return false;
            // A cold native load may already have restored this exact rig. Reuse it only after
            // positive readback, not merely because the same scene slot/generation was staged.
            if (existed && !forceAppearanceReconcile && entry != null && entry.AppliedGeneration == 0 &&
                RequiresShipyardProof(manifest.HasCustomRig, manifest.ModRig) && MatchesShipyardRig(clonedSaveable, manifest))
                entry.AppliedGeneration = manifest.Generation;
            if (!existed || forceAppearanceReconcile || entry == null || entry.AppliedGeneration != manifest.Generation)
            {
                bool rebuildExisting = existed && (forceAppearanceReconcile || entry == null || entry.AppliedGeneration != manifest.Generation);
                bool freshPristineClone = !existed && entry != null && entry.FromPristinePrototype;
                try
                {
                    ApplyVesselAppearanceAndDamage(
                        clonedSaveable, manifest.BoatIndex, manifest.Generation, manifest.PartLayout, manifest.HullColors,
                        manifest.HasCustomRig, manifest.Sails, manifest.ModRig,
                        manifest.Damage != null ? manifest.Damage.WaterLevel : 0f,
                        manifest.Damage != null ? manifest.Damage.HullDamage : 0f,
                        manifest.Damage != null ? manifest.Damage.Oakum : 1f, manifest.Rot,
                        hasDamage: manifest.Damage != null,
                        resetUnspecifiedToDefault: (!existed && !freshPristineClone) || forceAppearanceReconcile,
                        hidePurchaseUi: false, purchasable: null, forceRebuild: rebuildExisting);
                }
                catch (Exception e) when (RequiresShipyardProof(manifest.HasCustomRig, manifest.ModRig))
                {
                    if (entry != null) entry.AppliedGeneration = 0;
                    RigRetryAfter[manifest.BoatIndex] = Time.unscaledTime + 1f;
                    Plugin.Logger?.ReportError("[Shipyard] Cannot project ship " + manifest.BoatIndex, e, ref _rigFaults);
                    return false;
                }
                RigRetryAfter.Remove(manifest.BoatIndex);
                if (entry != null)
                    entry.AppliedGeneration = manifest.Generation;
                BoatLocator.ForceRescan();
                BubbleClientController.ApplyManifestReefState(
                    BoatLocator.FindByIndex(manifest.BoatIndex), manifest, newlyCreated: !existed);
            }

            BoatGenerationBook.Session.Set(manifest.BoatIndex, targetGen);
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
                    AnchorSync.ApplyAuthoritativeAnchorState(clonedSaveable.transform, anc, anchorCtrl, anchorSet, manifest.Anchor.CurrentLength, snapshot: manifest.Anchor);
                }
            }

            return true;
        }

        private static void EnsureStockRigCaptured(int key, SaveableObject saveable)
        {
            if (key <= 0 || saveable == null || _prototypePool.HasStockRig(key)) return;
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
                _prototypePool.SetStockRig(key, new StockRigSnapshot
                {
                    Sails = sailsList.ToArray(),
                    ModRig = modRig ?? "",
                    PartLayout = stockParts,
                    HullColors = stockColors,
                });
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

        internal static bool RequiresShipyardProof(bool custom, string modRig) =>
            custom && (!string.IsNullOrEmpty(modRig) || ShipyardExpansionRig.Present);

        // Restore option selectors on a failed local projection (including RefreshParts).
        // If a native loader fails after creating a sail, the caller still withholds the
        // new generation and the handover fences require a complete retry.
        private sealed class PartSelection : IDisposable
        {
            private BoatCustomParts _parts;
            private readonly int[] _before;
            internal PartSelection(BoatCustomParts parts)
            {
                _parts = parts;
                if (parts?.availableParts == null) return;
                _before = new int[parts.availableParts.Count];
                for (int i = 0; i < _before.Length; i++)
                    _before[i] = parts.availableParts[i]?.activeOption ?? -1;
            }
            internal void Accept() => _parts = null;
            public void Dispose()
            {
                if (_parts == null || _before == null || _parts.availableParts?.Count != _before.Length) return;
                try
                {
                    bool changed = false;
                    for (int i = 0; i < _before.Length; i++)
                    {
                        var part = _parts.availableParts[i];
                        if (part != null && part.activeOption != _before[i]) { part.activeOption = _before[i]; changed = true; }
                    }
                    if (changed) _parts.RefreshParts();
                }
                catch (Exception e) { Plugin.Logger?.ReportError("[Shipyard] Cannot restore local part selection", e, ref _rigFaults); }
            }
        }

        private static bool PartChoicesMatch(BoatCustomParts parts, int[] layout, bool requireSelected)
        {
            if (layout == null || layout.Length == 0) return true;
            if (parts?.availableParts == null || layout.Length > parts.availableParts.Count) return false;
            for (int i = 0; i < layout.Length; i++)
            {
                var p = parts.availableParts[i];
                int option = layout[i];
                if (p?.partOptions == null || option < -1 || option >= p.partOptions.Count ||
                    (option >= 0 && p.partOptions[option] == null) ||
                    (requireSelected && p.activeOption != option)) return false;
            }
            return true;
        }

        private static bool MatchesShipyardRig(SaveableObject root, VesselManifestDto manifest)
        {
            try
            {
                return PartChoicesMatch(root.GetComponent<BoatCustomParts>(), manifest.PartLayout, true) &&
                    BoatCloneRigBuilder.MatchesNativeRig(root, manifest.Sails) &&
                    ShipyardExpansionRig.MatchesLive(root.GetComponent<SaveableBoatCustomization>(), manifest.ModRig);
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[Shipyard] Cannot inspect the installed rig of ship " + manifest.BoatIndex, e, ref _rigFaults);
                return false;
            }
        }

        private static Runtime.CoopLog.Repeat _rigFaults;
        private static readonly Dictionary<int, float> RigRetryAfter = new Dictionary<int, float>();

        // Bootstrap can record a generation before native LoadData. A number, or a stale
        // clone sharing this scene index, cannot prove that the local hull can drive this rig.
        internal static bool RigReadyForAuthority(VesselManifestDto manifest, Transform hull, bool repair)
        {
            if (IsStaleRigManifest(manifest)) return false;
            if (!RequiresShipyardProof(manifest.HasCustomRig, manifest.ModRig)) return true;
            var root = RegisteredObject(manifest.BoatIndex);
            if (root == null || hull == null || !MatchesVesselRoot(manifest, root) ||
                root.GetComponent<Rigidbody>() == null || root.GetComponent<Rigidbody>() != BoatSync.FindBody(hull))
                return false;
            try
            {
                float now = Time.unscaledTime;
                if (repair && RigRetryAfter.TryGetValue(manifest.BoatIndex, out var next) && now < next) return false;
                if (MatchesShipyardRig(root, manifest))
                {
                    if (repair) BoatGenerationBook.Session.Set(manifest.BoatIndex, Math.Max(1u, manifest.Generation));
                    return true;
                }
                if (!repair || ShipyardSync.Suspended(manifest.BoatIndex)) return false;
                RigRetryAfter[manifest.BoatIndex] = now + 1f;
                // Only fitting state is repaired; never touch damage, position, money or the world.
                using (InteractionContext.Begin(InteractionSource.Baseline))
                {
                    using var options = new PartSelection(root.GetComponent<BoatCustomParts>());
                    if (!SetRecordedParts(root, manifest.PartLayout)) return false;
                    ApplyRigFromConfig(root, manifest.Sails, manifest.ModRig);
                    if (!MatchesShipyardRig(root, manifest)) return false;
                    options.Accept();
                }
                BoatGenerationBook.Session.Set(manifest.BoatIndex, Math.Max(1u, manifest.Generation));
                if (_clones.TryGetValue(manifest.BoatIndex, out var clone)) clone.AppliedGeneration = manifest.Generation;
                RigRetryAfter.Remove(manifest.BoatIndex);
                return true;
            }
            catch (Exception e)
            {
                Plugin.Logger?.ReportError("[Shipyard] Cannot stage the complete rig of ship " + manifest.BoatIndex, e, ref _rigFaults);
                return false;
            }
        }

        private static bool SetRecordedParts(SaveableObject root, int[] layout)
        {
            var parts = root.GetComponent<BoatCustomParts>();
            if (!PartChoicesMatch(parts, layout, false)) return false;
            if (layout == null || layout.Length == 0 || PartChoicesMatch(parts, layout, true)) return true;
            for (int i = 0; i < layout.Length; i++) parts.availableParts[i].activeOption = layout[i];
            parts.RefreshParts();
            return PartChoicesMatch(parts, layout, true);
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
            Quaternion rot,
            bool hasDamage,
            bool resetUnspecifiedToDefault,
            bool hidePurchaseUi,
            PurchasableBoat purchasable,
            bool forceRebuild)
        {
            if (saveable == null) return;
            if (!IsClonedSceneIndex(boatIndex))
            {
                TryCaptureLateVanillaHome(boatIndex, saveable);
                EnsureStockRigCaptured(boatIndex, saveable);
            }
            saveable.extraSetting = true;
            if (!IsClonedSceneIndex(boatIndex))
                ShowroomBoatGuard.ReleaseShowroomIfHeld(saveable.GetComponent<Rigidbody>());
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
                    // Callers place the hull after this, so its transform is not the wreck's pose yet.
                    BoatDamageSync.RestoreFlooding(saveable.transform, damage, null, rot);
                }
                else if (resetUnspecifiedToDefault)
                {
                    damage.waterLevel = 0f;
                    damage.hullDamage = 0f;
                    damage.oakum = 1f;
                    BoatDamageSync.RestoreFlooding(saveable.transform, damage, null);
                }
            }

            StockRigSnapshot stockRig = null;
            if (resetUnspecifiedToDefault)
            {
                if (!_prototypePool.TryGetStockRig(boatIndex, out stockRig) &&
                    _clones.TryGetValue(boatIndex, out CloneEntry cloneEntry) &&
                    cloneEntry != null)
                {
                    _prototypePool.TryGetStockRig(cloneEntry.PrefabIndex, out stockRig);
                }
            }

            BoatCustomParts parts = saveable.GetComponent<BoatCustomParts>();
            bool exact = RequiresShipyardProof(hasCustomRig, modRig);
            using var priorOptions = exact ? new PartSelection(parts) : null;
            if (exact && !PartChoicesMatch(parts, partLayout, false))
                throw new InvalidOperationException("The recorded shipyard part options are not available.");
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
                if (exact && !PartChoicesMatch(parts, partLayout, true))
                    throw new InvalidOperationException("The selected shipyard parts differ from the manifest.");
                ApplyRigFromConfig(saveable, sails, modRig);
            }
            else if (resetUnspecifiedToDefault && stockRig != null && stockRig.Sails != null && stockRig.Sails.Length > 0)
            {
                ApplyRigFromConfig(saveable, stockRig.Sails, stockRig.ModRig);
            }

            priorOptions?.Accept();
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
            BoatSync.ResetSafetyMonitor(saveable.transform);

            if (resetAnchorTransform && saveable.anchor != null)
            {
                ConfigurableJoint anchorJoint = saveable.anchor.GetComponent<ConfigurableJoint>();
                AnchorSync.PinHawseConnectedAnchor(saveable.anchor, anchorJoint);
                Vector3 anchorOffset = anchorJoint != null ? anchorJoint.connectedAnchor : new Vector3(0f, 0.5f, 1.5f);
                AnchorSync.PlaceAnchorBody(saveable.anchor, saveable.transform.TransformPoint(anchorOffset), rot);
            }
            else if (!resetAnchorTransform && saveable.anchor != null)
            {
                Vector3 anchorDelta = saveable.anchor.transform.position - localPos;
                if (anchorDelta.sqrMagnitude > 180f * 180f)
                {
                    ConfigurableJoint anchorJoint = saveable.anchor.GetComponent<ConfigurableJoint>();
                    AnchorSync.PinHawseConnectedAnchor(saveable.anchor, anchorJoint);
                    Vector3 anchorOffset = anchorJoint != null ? anchorJoint.connectedAnchor : new Vector3(0f, 0.5f, 1.5f);
                    AnchorSync.PlaceAnchorBody(saveable.anchor, saveable.transform.TransformPoint(anchorOffset) - Vector3.up * 4f, rot);
                }
            }
        }

        public static void MarkBootstrapApplied(int cloneSceneIndex, uint generation, bool deferLiveRigProof = false)
        {
            if (_clones.TryGetValue(cloneSceneIndex, out CloneEntry entry) && entry != null)
                entry.AppliedGeneration = deferLiveRigProof ? 0u : generation;
            if (cloneSceneIndex > 0 && cloneSceneIndex <= ushort.MaxValue)
                BoatGenerationBook.Session.Set((ushort)cloneSceneIndex, Math.Max(1u, generation));
        }

        /// <summary>
        /// Advances the locally recorded vessel generation after a pose-only relocation (recovery or
        /// debug teleport) without rebuilding masts, sails, or custom parts.
        /// </summary>
        internal static void AdvanceAppliedGeneration(int boatIndex, uint generation)
        {
            // Moving a hull proves its pose, not that a failed or deferred fit was installed.
            bool unproven = _clones.TryGetValue(boatIndex, out var clone) && clone.AppliedGeneration == 0;
            MarkBootstrapApplied(boatIndex, generation, deferLiveRigProof: unproven);
        }

        public static void ApplyManifestToVanillaVesselIfLoaded(VesselManifestDto manifest)
        {
            if (manifest == null || manifest.BoatIndex == 0 || manifest.IsDynamicClone || IsStaleRigManifest(manifest))
                return;
            uint targetGen = Math.Max(1u, manifest.Generation);
            if (GameState.playing && !GameState.currentlyLoading)
            {
                if (ShipyardSync.Suspended(manifest.BoatIndex))
                    return;
                if (SaveLoadManager.instance != null)
                {
                    SaveableObject so = RegisteredObject(manifest.BoatIndex);
                    if (so != null && (!so.extraSetting || IsHiddenStoredVanillaBoat(manifest.BoatIndex)))
                        HouseDoorSync.ResetVanillaCabin(manifest.BoatIndex, so, manifest.VesselId);
                    bool wasHidden = UnhideStoredVanillaVessel(manifest.BoatIndex, so);
                    bool needsApply = wasHidden ||
                        BoatGenerationBook.Session.Get(manifest.BoatIndex) != targetGen ||
                        (so != null && !so.extraSetting);
                    if (needsApply && so != null)
                    {
                        PurchasableBoat pb = so.GetComponent<PurchasableBoat>();
                        if (pb == null || !pb.isHouse)
                        {
                            if (RigRetryAfter.TryGetValue(manifest.BoatIndex, out var retry) && Time.unscaledTime < retry) return;
                            try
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
                                manifest.Rot,
                                hasDamage: manifest.Damage != null,
                                resetUnspecifiedToDefault: false,
                                hidePurchaseUi: true,
                                purchasable: pb,
                                forceRebuild: true);
                            }
                            catch (Exception e) when (RequiresShipyardProof(manifest.HasCustomRig, manifest.ModRig))
                            {
                                RigRetryAfter[manifest.BoatIndex] = Time.unscaledTime + 1f;
                                Plugin.Logger?.ReportError("[Shipyard] Cannot project vanilla ship " + manifest.BoatIndex, e, ref _rigFaults);
                                return;
                            }
                            RigRetryAfter.Remove(manifest.BoatIndex);
                            bool anchorSet = manifest.Anchor != null && manifest.Anchor.Set;
                            ApplyVesselPoseAndAnchor(so, manifest.RealPos, manifest.Rot, resetAnchorTransform: !anchorSet);
                            if (manifest.Anchor != null)
                            {
                                RopeControllerAnchor anchorCtrl = so.GetComponentInChildren<RopeControllerAnchor>(true);
                                Anchor anc = anchorCtrl != null && anchorCtrl.joint != null
                                    ? anchorCtrl.joint.GetComponent<Anchor>()
                                    : (so.anchor != null ? so.anchor.GetComponent<Anchor>() : so.GetComponentInChildren<Anchor>(true));
                                AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anc, anchorCtrl, anchorSet, manifest.Anchor.CurrentLength, snapshot: manifest.Anchor);
                            }
                            if (wasHidden) BoatLocator.ForceRescan();
                            BubbleClientController.ApplyManifestReefState(BoatLocator.FindByIndex(manifest.BoatIndex), manifest);
                            return;
                        }
                    }
                }
            }
            // Before native load a generation identifies routing, not a proven SE rig.
            if (!RequiresShipyardProof(manifest.HasCustomRig, manifest.ModRig))
                BoatGenerationBook.Session.Set(manifest.BoatIndex, targetGen);
        }

        private static void ApplyRigFromConfig(SaveableObject clonedSaveable, NetSailConfiguration[] sails, string modRig)
            => BoatCloneRigBuilder.ApplyRigFromConfig(clonedSaveable, sails, modRig, _mastDetachAllRopes);

    }
}

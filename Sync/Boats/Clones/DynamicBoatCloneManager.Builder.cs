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
        private static bool CloneFromPrototype(
            int cloneSceneIndex,
            Guid vesselId,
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
                ClearBoatPhysicsPaused(clonedSaveable);
                BoatCloneMaterials.PrepareClone(clonedBody, null, fromPrototype: true);
                BoatColorsCompat.CacheClone(clonedSaveable, proto.PrefabIndex, cloneSceneIndex);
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

                NpcBoatPatches.StripInheritedTowableSets(clonedBody);
                // Assign unique sceneIndices and reset non-serialized mooring fields.
                Rigidbody clonedHullRb = clonedBody.GetComponent<Rigidbody>();
                BoatMooringRopes clonedMoorings = clonedBody.GetComponent<BoatMooringRopes>();
                var registeredIndices = new Dictionary<int, SaveableObject> { [cloneSceneIndex] = clonedSaveable };
                BoatCloneMooringAnchorBinder.ResetClonedMooringsAndAdjusters(
                    clonedBody,
                    clonedHullRb,
                    cloneSceneIndex,
                    registeredIndices,
                    ResetSaveableFlags,
                    _ropeSpring,
                    _ropeInitialParent,
                    _ropeBoatRb,
                    _ropeLengthAdjuster);

                AssignRemainingChildSaveableIndices(clonedBody, clonedSaveable, cloneSceneIndex, registeredIndices);

                // Position cloned WalkCol in an isolated horizontal/vertical slot.
                Transform clonedWalkCol = null;
                if (clonedWalkColObj != null)
                {
                    int slotOrdinal = BoatClonePolicy.WalkColliderOrdinal(cloneSceneIndex);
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

                // Wake the native anchor from the same three-level hierarchy in either clone path.
                if (clonedAnchorObj != null)
                {
                    Transform anchorSupport = CreateClonedAnchorSupport(clonedHullRb);
                    clonedAnchorObj.name = proto.AnchorObj.name + "_CoopClone_" + cloneSceneIndex;
                    Anchor clonedAnchor = PrepareClonedAnchor(clonedAnchorObj, anchorSupport, clonedHullRb,
                        cloneSceneIndex, registeredIndices, out _);
                    clonedSaveable.anchor = clonedAnchor;
                    if (clonedMoorings != null)
                        clonedMoorings.anchor = clonedAnchor;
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

                BoatHorizon clonedHorizon = HullHorizon.Of(clonedBody.transform);
                ResetCloneHorizon(clonedHorizon);
                clonedBody.SetActive(false);
                clonedBody.transform.SetParent(shiftingWorld, true);
                clonedBody.SetActive(true);

                if (clonedAnchorObj != null && clonedAnchorObj.transform.parent != shiftingWorld)
                    clonedAnchorObj.transform.SetParent(shiftingWorld, true);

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
                    VesselId = vesselId,
                    PrefabIndex = proto.PrefabIndex,
                    AppliedGeneration = 0u,
                    FromPristinePrototype = true,
                    Body = clonedBody,
                    WalkCol = clonedWalkColObj,
                    AnchorObj = clonedAnchorObj,
                    Horizon = clonedHorizon,
                };
                entry.Registered = registeredIndices;
                _clones[cloneSceneIndex] = entry;
                LeopardCompat.OnCloneCreated(cloneSceneIndex, clonedBody);

                Plugin.Logger?.LogInfo("[BoatClone] Created dynamic boat sceneIndex=" + cloneSceneIndex +
                    " from pristine prototype=" + proto.PrefabIndex +
                    " registered=" + string.Join(",", registeredIndices.Keys));
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogError("[BoatClone] Failed to clone prototype=" + proto.PrefabIndex +
                    " into sceneIndex=" + cloneSceneIndex + ": " + ex);
                BoatCloneMaterials.ReleaseBeforeDestroy(clonedBody);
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

        private const string CloneAnchorSupportName = "CoopAnchorParent";

        private static Transform CreateClonedAnchorSupport(Rigidbody hull)
        {
            if (hull == null || hull.gameObject.activeInHierarchy)
                throw new InvalidOperationException("Prepare the clone's anchor on an inactive hull Rigidbody.");
            Transform root = hull.transform;

            // A live template can itself be a clone. Its separately parented anchor is not
            // copied with the hull, but its old support is. Strip only empty, transform-only
            // supports on the inactive copy, never the source or any native hull content.
            for (int i = root.childCount - 1; i >= 0; i--)
            {
                Transform child = root.GetChild(i);
                if (child.name == CloneAnchorSupportName && child.childCount == 0 &&
                    child.GetComponents<Component>().Length == 1)
                    UnityEngine.Object.DestroyImmediate(child.gameObject);
            }

            var support = new GameObject(CloneAnchorSupportName).transform;
            support.SetParent(root, false);
            support.localPosition = Vector3.zero;
            support.localRotation = Quaternion.identity;
            support.localScale = Vector3.one;
            // Awake moves Anchor -> shiftingWorld but captures this Transform for later ResetAnchor.
            // The support is not a SaveableObject and is destroyed together with the hull.
            return support;
        }

        private static Anchor PrepareClonedAnchor(GameObject obj, Transform support, Rigidbody hull,
            int cloneSceneIndex, Dictionary<int, SaveableObject> registeredIndices, out ConfigurableJoint joint)
        {
            Anchor anchor = obj.GetComponent<Anchor>();
            joint = obj.GetComponent<ConfigurableJoint>();
            if (anchor == null || joint == null || obj.activeInHierarchy)
                throw new InvalidOperationException("The staged clone must carry an inactive native anchor with its joint.");

            // Strip any HooksHangMore AttachableItem inherited from the template before activation so
            // HHM's AwakePatch adds exactly one clean instance instead of creating duplicate components.
            HooksHangMoreCompat.StripInheritedAttachables(obj);

            obj.transform.SetParent(support, false);
            // Stock anchor joints use autoConfigureConnectedAnchor. Preserve the native
            // rebind order of both clone paths: resolve the connection on the new body,
            // then use that body-local point as the anchor's Awake/reset position.
            joint.connectedBody = hull;
            obj.transform.localPosition = joint.connectedAnchor;
            obj.transform.localRotation = Quaternion.identity;
            if (_anchorSet != null) _anchorSet.SetValue(anchor, false);
            SaveableObject anchorSaveable = obj.GetComponent<SaveableObject>();
            if (anchorSaveable != null)
            {
                int anchorSceneIndex = RegisterAttachment(cloneSceneIndex, AnchorSlotOffset, anchorSaveable, registeredIndices, anchor: true);
                anchorSaveable.sceneIndex = anchorSceneIndex;
                anchorSaveable.extraSetting = false;
                ResetSaveableFlags(anchorSaveable);
            }
            return anchor;
        }

        internal static int RegisterAttachment(int root, int offset, SaveableObject child,
            Dictionary<int, SaveableObject> registered, bool anchor = false)
        {
            if (root == 0) return 0;
            if (registered.TryGetValue(child.sceneIndex, out var previous) && ReferenceEquals(previous, child))
                return child.sceneIndex;
            var objects = SaveLoadManager.instance.GetCurrentObjects();
            bool Occupied(int slot) => registered.ContainsKey(slot) ||
                (objects != null && slot < objects.Length && objects[slot] != null);
            int index = BoatClonePolicy.AttachmentSlot(root, offset, anchor, Occupied, ref _nextOverflowChildSlot);
            if (index >= OverflowChildSlotStart) EnsureRegistryCapacity(index + 16);
            registered.Add(index, child);
            return index;
        }

        private static void AssignRemainingChildSaveableIndices(
            GameObject clonedBody,
            SaveableObject clonedSaveable,
            int cloneSceneIndex,
            Dictionary<int, SaveableObject> registeredIndices)
        {
            SaveableObject[] childSaveables = clonedBody.GetComponentsInChildren<SaveableObject>(true);
            if (childSaveables == null) return;
            int nextSubSlot = 1;
            for (int i = 0; i < childSaveables.Length; i++)
            {
                SaveableObject childSo = childSaveables[i];
                if (childSo == null || childSo == clonedSaveable)
                    continue;
                if (registeredIndices.TryGetValue(childSo.sceneIndex, out var assigned) && ReferenceEquals(assigned, childSo))
                    continue;
                while (nextSubSlot < AnchorSlotOffset && registeredIndices.ContainsKey(cloneSceneIndex + nextSubSlot))
                    nextSubSlot++;
                childSo.sceneIndex = RegisterAttachment(cloneSceneIndex, nextSubSlot++, childSo, registeredIndices);
                childSo.extraSetting = false;
                ResetSaveableFlags(childSo);
            }
        }

        private static bool CloneTemplateCore(
            int cloneSceneIndex,
            int templatePrefabIndex,
            Guid vesselId,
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
                NpcBoatPatches.StripInheritedTowableSets(clonedBody);

                SaveableObject clonedSaveable = clonedBody.GetComponent<SaveableObject>();
                if (clonedSaveable == null)
                    throw new InvalidOperationException("Template hull missing SaveableObject.");

                // A live template can be held by Showroom or BoatSync. Instantiate
                // copies the disabled switcher and its public paused flag too.
                ClearBoatPhysicsPaused(clonedSaveable);
                BoatCloneMaterials.PrepareClone(clonedBody, templateBody, fromPrototype: false);
                BoatColorsCompat.CacheClone(clonedSaveable, templatePrefabIndex, cloneSceneIndex);
                clonedSaveable.sceneIndex = cloneSceneIndex;
                clonedSaveable.extraSetting = false;
                ResetSaveableFlags(clonedSaveable);

                // 2. Clone the walk deck and reconnect the hull before either copy wakes.
                BoatRefs clonedRefs = clonedBody.GetComponent<BoatRefs>();
                Transform walkColParent = null;
                Transform clonedWalkCol = null;
                if (clonedRefs != null && clonedRefs.walkCol != null)
                {
                    Transform templateWalkCol = clonedRefs.walkCol;
                    walkColParent = templateWalkCol.parent;

                    int slotOrdinal = BoatClonePolicy.WalkColliderOrdinal(cloneSceneIndex);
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
                    strippedRuntime += StripCopiedTrapdoorColliders(templateBody.transform, walkMap);
                    // The template deck also carries live item proxies, sail col checkers, and when
                    // the local player stands on the template, the player's controller. Copies would
                    // drive the template's items and overwrite Refs.charController / Refs.observerMirror on Awake.
                    strippedRuntime += StripRuntimeOnlyObjects(clonedWalkCol);
                    RemapWalkLinks(clonedRefs, clonedWalkCol, walkMap);
                }
                NormalizeCabinDoors(templateBody, clonedBody.transform, clonedWalkCol, bodyTransformMap);
                PrepareCopiedMasts(clonedBody, clonedRefs, suppressDefaultSails);

                // 3. Reset MooringSet & PickupableBoatMooringRopes cleanly to coil poses (template might be moored!).
                var ropeRemap = new Dictionary<PickupableBoatMooringRope, PickupableBoatMooringRope>();
                Rigidbody clonedBodyRbForRopes = clonedBody.GetComponent<Rigidbody>();

                BoatMooringRopes clonedMoorings = clonedBody.GetComponent<BoatMooringRopes>();
                var registeredIndices = new Dictionary<int, SaveableObject> { [cloneSceneIndex] = clonedSaveable };
                ReattachAndResetTemplateRopes(
                    clonedBody,
                    clonedBodyRbForRopes,
                    templateMoorings,
                    templateRopes,
                    bodyTransformMap,
                    ropeRemap,
                    cloneSceneIndex,
                    registeredIndices);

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

                // 4. Clone Anchor under the retained attachment while the hull is still inactive.
                Rigidbody clonedBodyRbForAnchor = clonedBody.GetComponent<Rigidbody>();
                if (templateAnchor != null)
                {
                    AnchorSync.PinHawseConnectedAnchor(templateAnchor, null);
                    Transform anchorSupport = CreateClonedAnchorSupport(clonedBodyRbForAnchor);
                    clonedAnchorObj = UnityEngine.Object.Instantiate(templateAnchor.gameObject, anchorSupport);
                    clonedAnchorObj.name = templateAnchor.name + "_CoopClone_" + cloneSceneIndex;
                    MapHierarchyRecursive(templateAnchor.transform, clonedAnchorObj.transform, bodyTransformMap);

                    Anchor clonedAnchor = PrepareClonedAnchor(clonedAnchorObj, anchorSupport, clonedBodyRbForAnchor,
                        cloneSceneIndex, registeredIndices, out ConfigurableJoint clonedJoint);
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

                BoatHorizon clonedHorizon = HullHorizon.Of(clonedBody.transform);
                ResetCloneHorizon(clonedHorizon);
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
                    VesselId = vesselId,
                    PrefabIndex = templatePrefabIndex,
                    AppliedGeneration = 0u,
                    Body = clonedBody,
                    WalkCol = clonedWalkColObj,
                    AnchorObj = clonedAnchorObj,
                    Horizon = clonedHorizon,
                };
                entry.Registered = registeredIndices;
                _clones[cloneSceneIndex] = entry;
                LeopardCompat.OnCloneCreated(cloneSceneIndex, clonedBody);

                Plugin.Logger?.LogInfo("[BoatClone] Created dynamic boat sceneIndex=" + cloneSceneIndex +
                    " from template=" + templatePrefabIndex +
                    " registered=" + string.Join(",", registeredIndices.Keys) +
                    " strippedRuntime=" + strippedRuntime);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogError("[BoatClone] Failed to clone template=" + templatePrefabIndex +
                    " into sceneIndex=" + cloneSceneIndex + ": " + ex);
                BoatCloneMaterials.ReleaseBeforeDestroy(clonedBody);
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
            => BoatCloneRigBuilder.CollectMastAttachments(masts);

        private static void DestroySailAndSatellites(GameObject sail, Transform cloneRoot, HashSet<Transform> protectedTransforms)
            => BoatCloneRigBuilder.DestroySailAndSatellites(sail, cloneRoot, protectedTransforms);

        private static void DestroyCopiedSails(Mast mast, Transform cloneRoot, HashSet<Transform> protectedTransforms)
            => BoatCloneRigBuilder.DestroyCopiedSails(mast, cloneRoot, protectedTransforms, _mastDetachAllRopes);

        private static void StripOrphanedSailControllers(Transform cloneRoot, HashSet<Transform> protectedTransforms)
            => BoatCloneRigBuilder.StripOrphanedSailControllers(cloneRoot, protectedTransforms);

        // Instantiate remaps references inside the hull, but the walk deck was copied separately.
        // Keep hull-local and external references intact, including mixed childOptions arrays.
        private static void RemapWalkLinks(BoatRefs hull, Transform deck, Dictionary<Transform, Transform> walkMap)
        {
            Transform Remap(Transform source) =>
                source != null && walkMap.TryGetValue(source, out var copy) && copy != null ? copy : source;
            GameObject RemapObject(GameObject source) => source != null ? Remap(source.transform).gameObject : null;

            hull.walkCol = deck;
            foreach (var embark in hull.GetComponentsInChildren<BoatEmbarkCollider>(true))
                embark.walkCollider = Remap(embark.walkCollider);
            foreach (var option in hull.GetComponentsInChildren<BoatPartOption>(true))
            {
                option.walkColObject = RemapObject(option.walkColObject);
                if (option.childOptions == null) continue;
                for (int j = 0; j < option.childOptions.Length; j++)
                    option.childOptions[j] = RemapObject(option.childOptions[j]);
            }
            foreach (var mast in hull.GetComponentsInChildren<Mast>(true))
                mast.walkColMast = Remap(mast.walkColMast);
            foreach (var ladder in hull.GetComponentsInChildren<GPButtonRatlines>(true))
                ladder.hardTeleportPos = Remap(ladder.hardTeleportPos);
            foreach (var door in hull.GetComponentsInChildren<GPButtonHouseDoor>(true))
                door.walkCol = Remap(door.walkCol);
        }

        private static void NormalizeCabinDoors(GameObject template, Transform body, Transform deck,
            Dictionary<Transform, Transform> bodyMap)
        {
            foreach (var source in template.GetComponentsInChildren<GPButtonHouseDoor>(true))
            {
                if (!bodyMap.TryGetValue(source.transform, out var copy) || copy == null) continue;
                // Awake captures localRotation as closed. A live template can be open or mid-swing.
                copy.localRotation = CabinDoorMotion.ClosedRotation(source);
            }
            // Validate every copy, even when the template or walk-deck mapping was incomplete.
            // Native motion and OnDisable will write through any surviving walkCol reference.
            foreach (var door in body.GetComponentsInChildren<GPButtonHouseDoor>(true))
            {
                var collider = door.walkCol;
                if (collider == null) continue;
                if (collider.IsChildOf(body) || (deck != null && collider.IsChildOf(deck)))
                    collider.localRotation = door.transform.localRotation;
                else
                    door.walkCol = null;
            }
        }

        private static void PrepareCopiedMasts(GameObject body, BoatRefs refs, bool suppressDefaultSails)
        {
            var masts = body.GetComponentsInChildren<Mast>(true);
            var attachments = CollectMastAttachments(masts);
            var rb = body.GetComponent<Rigidbody>();
            foreach (var mast in masts)
            {
                if (mast == null) continue;
                mast.shipRigidbody = rb;
                DestroyCopiedSails(mast, body.transform, attachments);
                if (!suppressDefaultSails) continue;
                mast.startSailPrefab = null;
                mast.startSailPrefabs = Array.Empty<GameObject>();
            }
            // BoatRefs.RegisterMast populates a fresh array on Awake.
            if (refs != null) refs.masts = Array.Empty<Mast>();
            StripOrphanedSailControllers(body.transform, attachments);
        }

        private static void MapHierarchyRecursive(Transform src, Transform dst, Dictionary<Transform, Transform> map)
        {
            if (src == null || dst == null) return;
            map[src] = dst;
            int count = Math.Min(src.childCount, dst.childCount);
            for (int i = 0; i < count; i++)
                MapHierarchyRecursive(src.GetChild(i), dst.GetChild(i), map);
        }

        // Both public distance fields are serialized by Instantiate. The switcher
        // can run before the clone's first Update and hide it at the template's port.
        private static void ResetCloneHorizon(BoatHorizon horizon)
        {
            if (horizon == null) return;
            horizon.distanceToPlayer = 0f;
            horizon.closeToPlayer = false;
            NpcBoatPatches.ClearCooldown(horizon);
        }

        private static void RegisterHorizonInSwitcher(BoatHorizon horizon)
        {
            // The switcher turns off the horizon's parent, so a horizon outside a hull body would hide the world.
            if (!HullHorizon.Drives(horizon)) return;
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

        // The native switcher re-enables every listed hull within 10 km each frame, so a
        // hidden stock hull must leave its list until it is shown again.
        private static void SetHorizonManaged(SaveableObject so, bool managed)
        {
            BoatHorizon[] horizons = so.GetComponentsInChildren<BoatHorizon>(true);
            if (horizons.Length == 0) return;
            if (!managed)
                PruneHorizonSwitcher(new HashSet<BoatHorizon>(horizons));
            else
                foreach (BoatHorizon horizon in horizons)
                {
                    if (horizon == null) continue;
                    // While unlisted, BoatHorizon.Update() never ran; clear stale distance and
                    // cooldown so the hull does not re-hide, stay sunk, or stay kinematic for up to 20 s.
                    horizon.distanceToPlayer = 0f;
                    NpcBoatPatches.ClearCooldown(horizon);
                    RegisterHorizonInSwitcher(horizon);
                }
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
            _trapdoorWalkCol = typeof(GPButtonTrapdoor).GetField("walkCol", flags);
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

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

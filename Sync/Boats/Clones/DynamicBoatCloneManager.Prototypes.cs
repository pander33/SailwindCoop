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
        private static void EnsurePrototypeCaptured(int prefabIndex, SaveableObject templateSaveable)
        {
            if (prefabIndex <= 0 || prefabIndex >= FirstClonedSceneIndex || templateSaveable == null)
                return;
            if (_prototypePool.HasValidPrototype(prefabIndex))
                return;

            EnsureReflection();
            GameObject templateBody = templateSaveable.gameObject;
            if (templateBody == null) return;

            GameObject prototypeRoot = _prototypePool.EnsurePrototypeRoot();
            GameObject container = new GameObject("Proto_" + prefabIndex);
            container.transform.SetParent(prototypeRoot.transform, false);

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
                    StripCopiedTrapdoorColliders(templateBody.transform, walkMap);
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

                // 3. Reattach any moored ropes back onto protoBody at exact coil poses (supports both
                // mooringSet-backed hulls and hulls like #20 Sanbuq / #40 Cog whose mooringSet is null).
                var ropeRemap = new Dictionary<PickupableBoatMooringRope, PickupableBoatMooringRope>();
                BoatMooringRopes protoMoorings = protoBody.GetComponent<BoatMooringRopes>();
                ReattachAndResetTemplateRopes(
                    protoBody,
                    protoHullRb,
                    templateMoorings,
                    templateRopes,
                    bodyTransformMap,
                    ropeRemap,
                    cloneSceneIndex: 0,
                    registeredIndices: null);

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
                    AnchorSync.PinHawseConnectedAnchor(templateAnchor, null);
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
                BoatHorizon protoHorizon = HullHorizon.Of(protoBody.transform);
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

                _prototypePool.StorePrototype(prefabIndex, new HullPrototype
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
                });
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

        private static void ReattachAndResetTemplateRopes(
            GameObject targetBody,
            Rigidbody targetBodyRb,
            BoatMooringRopes templateMoorings,
            PickupableBoatMooringRope[] templateRopes,
            Dictionary<Transform, Transform> bodyTransformMap,
            Dictionary<PickupableBoatMooringRope, PickupableBoatMooringRope> ropeRemap,
            int cloneSceneIndex,
            Dictionary<int, SaveableObject> registeredIndices)
        {
            BoatMooringRopes targetMoorings = targetBody != null ? targetBody.GetComponent<BoatMooringRopes>() : null;
            if (targetMoorings == null) return;

            targetMoorings.mooringFront = null;
            targetMoorings.mooringBack = null;

            bool hasMooringSet = targetMoorings.mooringSet != null &&
                targetMoorings.mooringSet.ropes != null &&
                targetMoorings.mooringSet.ropes.Length > 0;
            int ropeCount = hasMooringSet
                ? targetMoorings.mooringSet.ropes.Length
                : (targetMoorings.ropes != null ? targetMoorings.ropes.Length : 0);
            if (ropeCount <= 0) return;

            if (targetMoorings.ropes == null || targetMoorings.ropes.Length != ropeCount)
                targetMoorings.ropes = new PickupableBoatMooringRope[ropeCount];

            for (int i = 0; i < ropeCount; i++)
            {
                SaveableObject ropeSo = hasMooringSet
                    ? targetMoorings.mooringSet.ropes[i]
                    : (targetMoorings.ropes[i] != null ? targetMoorings.ropes[i].GetComponent<SaveableObject>() : null);
                GameObject ropeObj = ropeSo != null
                    ? ropeSo.gameObject
                    : (targetMoorings.ropes[i] != null ? targetMoorings.ropes[i].gameObject : null);
                if (ropeObj == null) continue;

                PickupableBoatMooringRope srcTemplateRope = ResolveTemplateRope(templateMoorings, templateRopes, i);
                Transform mappedInitialParent = null;
                if (srcTemplateRope != null && _ropeInitialParent != null)
                {
                    var origParent = _ropeInitialParent.GetValue(srcTemplateRope) as Transform;
                    if (origParent != null && bodyTransformMap != null && bodyTransformMap.TryGetValue(origParent, out Transform mp) && mp != null)
                        mappedInitialParent = mp;
                }

                if (!ropeObj.transform.IsChildOf(targetBody.transform))
                {
                    Transform targetParent = mappedInitialParent
                        ?? (hasMooringSet ? targetMoorings.mooringSet.transform : FindSiblingRopeParent(targetMoorings, targetBody.transform))
                        ?? targetBody.transform;
                    GameObject dupRopeObj = UnityEngine.Object.Instantiate(ropeObj, targetParent);
                    dupRopeObj.name = cloneSceneIndex > 0 ? (ropeObj.name + "_CoopClone_" + cloneSceneIndex) : ropeObj.name;
                    if (bodyTransformMap != null)
                        MapHierarchyRecursive(ropeObj.transform, dupRopeObj.transform, bodyTransformMap);
                    StripRuntimeOnlyObjects(dupRopeObj.transform);
                    ropeObj = dupRopeObj;
                    ropeSo = dupRopeObj.GetComponent<SaveableObject>();
                    if (hasMooringSet)
                        targetMoorings.mooringSet.ropes[i] = ropeSo;
                }
                else if (mappedInitialParent != null && ropeObj.transform.parent != mappedInitialParent)
                {
                    ropeObj.transform.SetParent(mappedInitialParent, false);
                }

                SpringJoint ropeSj = ropeObj.GetComponent<SpringJoint>();
                if (ropeSj != null) UnityEngine.Object.DestroyImmediate(ropeSj);
                Rigidbody ropeRb = ropeObj.GetComponent<Rigidbody>();
                if (ropeRb != null && !ropeRb.isKinematic)
                {
                    ropeRb.velocity = Vector3.zero;
                    ropeRb.angularVelocity = Vector3.zero;
                    ropeRb.isKinematic = true;
                }

                if (ropeSo != null)
                {
                    int expectedIdx = RegisterAttachment(cloneSceneIndex, i + 1, ropeSo, registeredIndices);
                    ropeSo.sceneIndex = expectedIdx;
                    ropeSo.extraSetting = false;
                    ResetSaveableFlags(ropeSo);
                }

                PickupableBoatMooringRope targetRope = ropeObj.GetComponent<PickupableBoatMooringRope>();
                targetMoorings.ropes[i] = targetRope;
                if (targetRope != null)
                {
                    targetRope.held = null;
                    if (targetRope.gameObject.layer == 2) targetRope.gameObject.layer = 0;
                    Collider ropeCol = targetRope.GetComponent<Collider>();
                    if (ropeCol != null) ropeCol.enabled = true;
                    if (srcTemplateRope != null && ropeRemap != null)
                        ropeRemap[srcTemplateRope] = targetRope;
                    if (_ropeSpring != null) _ropeSpring.SetValue(targetRope, null);
                    if (_ropeInitialParent != null) _ropeInitialParent.SetValue(targetRope, targetRope.transform.parent);
                    if (_ropeBoatRb != null && targetBodyRb != null) _ropeBoatRb.SetValue(targetRope, targetBodyRb);
                    bool hasInitialPose = srcTemplateRope != null &&
                        _ropeInitialParent != null &&
                        _ropeInitialParent.GetValue(srcTemplateRope) != null;
                    if (hasInitialPose)
                    {
                        if (_ropeInitialPos != null && _ropeInitialPos.GetValue(srcTemplateRope) is Vector3 v)
                            targetRope.transform.localPosition = v;
                        if (_ropeInitialRot != null && _ropeInitialRot.GetValue(srcTemplateRope) is Quaternion q)
                            targetRope.transform.localRotation = q;
                    }
                }
            }
        }

        private static PickupableBoatMooringRope ResolveTemplateRope(
            BoatMooringRopes templateMoorings,
            PickupableBoatMooringRope[] templateRopes,
            int index)
        {
            if (templateRopes != null && index >= 0 && index < templateRopes.Length && templateRopes[index] != null)
                return templateRopes[index];
            if (templateMoorings != null && templateMoorings.mooringSet != null &&
                templateMoorings.mooringSet.ropes != null &&
                index >= 0 && index < templateMoorings.mooringSet.ropes.Length &&
                templateMoorings.mooringSet.ropes[index] != null)
            {
                return templateMoorings.mooringSet.ropes[index].GetComponent<PickupableBoatMooringRope>();
            }
            return null;
        }

        private static Transform FindSiblingRopeParent(BoatMooringRopes moorings, Transform bodyRoot)
        {
            if (moorings == null || moorings.ropes == null || bodyRoot == null)
                return null;
            for (int i = 0; i < moorings.ropes.Length; i++)
            {
                PickupableBoatMooringRope r = moorings.ropes[i];
                if (r != null && r.transform.parent != null && r.transform.IsChildOf(bodyRoot))
                    return r.transform.parent;
            }
            return null;
        }

    }
}
